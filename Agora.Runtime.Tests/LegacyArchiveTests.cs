using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class LegacyArchiveTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void LegacyForestPreservesEveryMessageAndSelectedBranchesWithoutCloningInputs()
    {
        string path = Archive([
            Message("a", "u", "MODEL", 2), Message("u", null, "USER", 1),
            Message("b", "u", "MODEL", 3), Message("u2", "a", "USER", 4), Message("a2", "u2", "MODEL", 5),
            Message("u3", "b", "USER", 6), Message("a3", "u3", "MODEL", 7),
            Message("tool_x", "a", "MODEL", 3), Message("result_x", "tool_x", "USER", 4)
        ], new Dictionary<string,string> { ["null"] = "u", ["u"] = "b", ["b"] = "u3", ["u3"] = "a3", ["a"] = "u2" });
        using var archive = new NativeArchive(path, Token);
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(store, archive, false, path + ".workspace", Token);
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(9, graph.Messages.Count);
        Assert.Equal(3, graph.Runs.Count);
        var root = graph.Runs.Single(run => run.ParentRunId is null);
        Assert.True(root.Payload.Element.GetProperty("legacyAmbiguous").GetBoolean());
        Assert.Equal(5, graph.Messages.Count(row => row.RunId == root.Id));
        Assert.Equal(new[] { "u", "b", "u3", "a3" }, DesktopRuntime.SelectedMessages(graph).Select(row => row.Id));
        Assert.Equal(graph.Messages.Single(row => row.Id == "u3").RunId, graph.RunSelections.Single(edge => edge.ParentId == root.Id).ChildId);
        Assert.Equal(0, graph.Messages.Single(row => row.Id == "u").ConsumedAtPass);
        Assert.Null(graph.Messages.Single(row => row.Id == "result_x").ConsumedAtPass);
        Assert.Equal("kept-u", graph.Messages.Single(row => row.Id == "u").Payload.Element.GetProperty("unknown").GetString());
        using var second = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(second, archive, false, path + ".workspace", Token);
        Assert.Equal(graph.Runs.Select(row => row.Id), second.ReadSnapshot("c")!.Runs.Select(row => row.Id));
        string exported = path + ".roundtrip";
        NativeConversationArchive.Export(store, exported, path + ".workspace", Token);
        using var roundtrip = new NativeArchive(exported, Token);
        Assert.Equal(3, roundtrip.GraphRecords(Token).Count(record => record.Array == "runs"));
        Assert.Equal(9, roundtrip.GraphRecords(Token).Count(record => record.Array == "messages"));
    }

    [Fact]
    public void LegacyOrphansAndInterruptedWorkBecomeTerminalWithoutResuming()
    {
        string path = Archive([Message("orphan", null, "MODEL", 1), Message("u", "orphan", "USER", 2),
            Message("a", "u", "MODEL", 3, "THINKING"), Message("err", null, "ERROR", 4, "ERROR")]);
        using var archive = new NativeArchive(path, Token);
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(store, archive, false, path + ".workspace", Token);
        var graph = store.ReadSnapshot("c")!;
        Assert.Equal(3, graph.Runs.Count);
        Assert.All(graph.Runs, run => Assert.False(run.IsLive));
        var run = graph.Runs.Single(run => run.Id == graph.Messages.Single(row => row.Id == "a").RunId);
        Assert.Equal(RunEndReason.ProcessRecovered, run.EndReason);
        Assert.Equal(StoredMessageStatus.Stopped, graph.Messages.Single(row => row.Id == "a").Status);
        Assert.Contains(graph.Runs, run => run.Status == RunStatus.Failed && run.EndReason == RunEndReason.ProviderError);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cycle")]
    [InlineData("mixed")]
    [InlineData("partial")]
    public void InvalidLegacyOwnershipFailsBeforeReplace(string kind)
    {
        var first = Message("u", kind == "missing" ? "absent" : kind == "cycle" ? "a" : null, "USER", 1);
        var second = Message("a", "u", "MODEL", 2);
        if (kind is "mixed" or "partial") second["runId"] = "old-run";
        if (kind == "mixed") second["runSequence"] = 1;
        string path = Archive([first, second]); using var archive = new NativeArchive(path, Token);
        using var store = NativeConversationArchiveTests.Seed(SqliteStorageSchemaTests.DatabasePath());
        Assert.Throws<InvalidDataException>(() => NativeConversationArchive.Import(store, archive, true, path + ".workspace", Token));
        Assert.Equal("title", store.ReadSnapshot("c")!.Conversation.Title);
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
    }

    private static JsonObject Message(string id, string? parent, string role, long time, string status = "SUCCESS") => new()
    {
        ["id"] = id, ["conversationId"] = "c", ["parentId"] = parent, ["participant"] = role,
        ["timestamp"] = time, ["status"] = status, ["text"] = "body-" + id, ["unknown"] = "kept-" + id
    };
    private static string Archive(JsonObject[] messages, Dictionary<string,string>? selections = null)
    {
        string path = SqliteStorageSchemaTests.DatabasePath() + ".agora";
        var conversation = new JsonObject { ["id"] = "c", ["title"] = "legacy", ["selectedBranchesJson"] = JsonSerializer.Serialize(selections ?? []) };
        var document = new JsonObject { ["conversations"] = new JsonArray(conversation), ["runs"] = new JsonArray(),
            ["messages"] = new JsonArray(messages.Select(row => (JsonNode)row).ToArray()), ["loops"] = new JsonArray(), ["tasks"] = new JsonArray() };
        NativeConversationArchiveTests.CreateArchive(path, 4, new Dictionary<string,string> { ["conversations.json"] = document.ToJsonString() });
        return path;
    }
}
