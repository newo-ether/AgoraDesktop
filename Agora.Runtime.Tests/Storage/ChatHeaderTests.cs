using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class ChatHeaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Only the explicit tick advances. The background scheduler never sees a due loop.
    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset start = DateTimeOffset.UnixEpoch;
        internal readonly AsyncLocal<DateTimeOffset?> Tick = new();
        public override DateTimeOffset GetUtcNow() => Tick.Value ?? start;
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("write", false)]
    [InlineData("start", false)]
    [InlineData("tick", false)]
    [InlineData("read", true)]
    [InlineData("write", true)]
    [InlineData("start", true)]
    [InlineData("tick", true)]
    public async Task PromptAndLoopMetadataDoNotDecodeHistory(string action, bool guardRun)
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        runtime.Settings.Update(root => root["systemPrompts"] = JsonNode.Parse("""[{"id":"a","title":"Alpha"}]"""));
        await runtime.SetConversationSystemPromptAsync("c", "a", Token);
        var loop = action == "tick" ? runtime.StartLoop("c", 10, 1) : null;
        var before = runtime.Store.ReadSnapshot("c")!;
        using var raw = Open(paths.Database);
        // A valid SQLite JSON object beyond the .NET decoder's depth limit makes
        // a full graph read fail deterministically, without a timing threshold.
        var marker = "{\"opaque\":" + new string('[', 70) + "0" + new string(']', 70) + "}";
        using var command = raw.CreateCommand();
        command.CommandText = guardRun
            ? "UPDATE runs SET payload=$payload WHERE id='r'"
            : "UPDATE messages SET payload=$payload WHERE id='m'";
        var payload = command.Parameters.AddWithValue("$payload", marker);
        Assert.Equal(1, command.ExecuteNonQuery());
        Assert.ThrowsAny<JsonException>(() => runtime.Store.ReadSnapshot("c"));
        Assert.Equal(before.Conversation, runtime.Store.ReadChatHeader("c"));
        switch (action)
        {
            case "read":
                Assert.Equal("a", runtime.ReadConversationSystemPromptId("c"));
                break;
            case "write":
                await runtime.SetConversationSystemPromptAsync("c", null, Token);
                Assert.Equal(JsonValueKind.Null, runtime.Store.ReadChatHeader("c")!.Payload.Element.GetProperty("systemPromptId").ValueKind);
                break;
            case "start":
                Assert.True(runtime.StartLoop("c", 10, 1).Active);
                break;
            case "tick":
                // No provider is authorized. The check must leave the occurrence unclaimed.
                clock.Tick.Value = loop!.NextFireAt!.Value;
                await runtime.TickAutomationAsync();
                Assert.Null(runtime.AutomationError);
                Assert.Equal(loop, Assert.Single(runtime.Automation.Loops));
                Assert.Empty(runtime.Automation.History);
                break;
        }
        payload.Value = guardRun ? Assert.Single(before.Runs).Payload.Json : before.Messages.Single(m => m.Id == "m").Payload.Json;
        Assert.Equal(1, command.ExecuteNonQuery());
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.ToArray(), after.Messages.ToArray());
        Assert.Equal(before.Runs.ToArray(), after.Runs.ToArray());
        Assert.Equal("kept", after.Conversation.Payload.Element.GetProperty("draft").GetString());
    }

    [Fact]
    public async Task HeaderOperationsRetainValidationAndExcludeSyncHiddenConversations()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.Throws<ArgumentException>(() => runtime.ReadConversationSystemPromptId(" "));
        Assert.Throws<ArgumentException>(() => runtime.StartLoop(" ", 10));
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.SetConversationSystemPromptAsync(" ", null, Token));
        var pair = new string('c', 64);
        SqliteConversationSyncTests.Send(runtime.Store, "c", "a");
        runtime.Store.ShareSync(pair, "c");
        var header = runtime.Store.ReadChatHeader("c")!;
        runtime.Store.EvictSync(pair, "c", header.DataChangedAt);
        Assert.Null(runtime.Store.ReadSnapshot("c"));
        Assert.Null(runtime.Store.ReadChatHeader("c"));
        Assert.Throws<InvalidOperationException>(() => runtime.StartLoop("c", 10));
        Assert.Throws<InvalidOperationException>(() => runtime.Store.SetConversationSystemPrompt(header, "a", 1));
        runtime.Settings.Update(root => root["systemPrompts"] = JsonNode.Parse("""[{"id":"a","title":"Alpha"}]"""));
        await runtime.SetConversationSystemPromptAsync("c", "a", Token);
        Assert.Equal("a", runtime.ReadConversationSystemPromptId("c"));
        Assert.Null(runtime.Store.ReadChatHeader("c"));
        Assert.Empty(runtime.Automation.Loops);
    }
}
