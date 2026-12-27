using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloBranchTests
{
    private const string Answer = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    [Fact]
    public async Task VisibleToolRowsHaveOneTerminalActionOwnerAndUseDesktopGraphMutations()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        int pass = 0;
        var tool = "data: " + JsonSerializer.Serialize(new { choices = new[] { new {
            delta = new { tool_calls = new[] { new { index = 0, id = "branch-call", function = new {
                name = "memory_create", arguments = "{\"name\":\"branch.md\",\"content\":\"saved\"}" } } } },
            finish_reason = "tool_calls" } } }) + "\n\ndata: [DONE]\n\n";
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref pass) == 1 ? tool : Answer, cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        var config = runtime.ReadChatModels("Relay:a").Configuration!;
        await (await runtime.SendAsync("c", "original", config, token: token))!.Completion.WaitAsync(token);
        using var session = new FiloSession(runtime);
        async Task<JsonElement> Dispatch(object command) => JsonSerializer.SerializeToElement(
            await session.DispatchAsync(JsonSerializer.SerializeToElement(command), token), JsonSerializerOptions.Web);
        async Task<JsonElement[]> Rows()
        {
            while (runtime.ReadGeneratingConversations().Contains("c")) await Task.Delay(15, token);
            return (await Dispatch(new { op = "page", id = "c" })).GetProperty("messages").EnumerateArray().ToArray();
        }
        static JsonElement Grant(JsonElement row) => row.GetProperty("actions");
        Task<JsonElement> Act(JsonElement row, string action) => Dispatch(new { op = "message-action", id = "c",
            action, text = "edited", messageId = Grant(row).GetProperty("messageId").GetString(),
            revision = Grant(row).GetProperty("revision").GetString() });
        var first = await Rows();
        Assert.Equal(new[] { "user", "assistant", "assistant" }, first.Select(r => r.GetProperty("role").GetString()));
        Assert.Equal("memory_create", first[1].GetProperty("activity").GetProperty("toolName").GetString());
        Assert.Contains("branch.md", first[1].GetProperty("activity").GetProperty("arguments").GetString());
        Assert.Equal(JsonValueKind.Null, Grant(first[1]).ValueKind);
        Assert.Equal("answer", first[2].GetProperty("text").GetString());
        Assert.False(Grant(first[0]).GetProperty("delete").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(first[0], "delete"));
        Assert.False(Grant(first[0]).GetProperty("forkConversation").GetBoolean());
        Assert.True(Grant(first[^1]).GetProperty("forkConversation").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(first[0], "forkConversation"));
        var all = await Act(first[^1], "forkConversation");
        var cloned = await Dispatch(new { op = "page", id = all.GetProperty("sessionId").GetString()! });
        Assert.Equal(first.Length, cloned.GetProperty("messages").GetArrayLength());
        var fork = await Act(first[^1], "fork");
        Assert.NotNull(runtime.Store.ReadSnapshot(fork.GetProperty("sessionId").GetString()!));
        var regenerated = await Act(first[^1], "regenerate");
        Assert.NotEmpty(regenerated.GetProperty("turnId").GetString()!);
        var next = await Rows();
        Assert.Equal(2, Grant(next[^1]).GetProperty("branchCount").GetInt32());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(first[^1], "delete"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(first[^1], "forkConversation"));
        var selected = await Act(next[^1], "previous");
        Assert.Equal(first[1].GetProperty("nativeId").GetString(), selected.GetProperty("targetMessageId").GetString());
        var previous = await Rows();
        Assert.Equal(first[^1].GetProperty("id").GetString(), previous[^1].GetProperty("id").GetString());
        selected = await Act(previous[^1], "next");
        Assert.Equal(next[^1].GetProperty("nativeId").GetString(), selected.GetProperty("targetMessageId").GetString());
        await Act((await Rows())[^1], "delete");
        Assert.Equal(1, Grant((await Rows())[^1]).GetProperty("branchCount").GetInt32());
        await Act((await Rows())[0], "edit");
        var edited = await Rows();
        Assert.Equal("edited", edited[0].GetProperty("text").GetString());
        Assert.Equal(2, Grant(edited[0]).GetProperty("branchCount").GetInt32());
        Assert.Equal(3, runtime.ReadChatCatalog().Count);
    }
}
