using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteProjectionTests
{
    private static readonly string Pair = new('a', 64);
    // SQLite accepts this object. The .NET graph reader stops at depth 64.
    private static readonly string Marker = "{\"opaque\":" + new string('[', 70) + "0" + new string(']', 70) + "}";

    [Theory]
    [InlineData(RunStatus.Active)]
    [InlineData(RunStatus.Stopping)]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Stopped)]
    [InlineData(RunStatus.Failed)]
    public void IdleGuardsMatchEveryRunStatusAndIgnoreOtherConversations(RunStatus status)
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteConversationSyncTests.Send(store, "other", "b", settle: false);
        SqliteConversationSyncTests.Send(store, "c", "a");
        store.ShareSync(Pair, "c");
        using var raw = Open(path);
        using var update = raw.CreateCommand();
        update.CommandText = """
            UPDATE runs SET status=$status, stop_at=CASE WHEN $status=1 THEN 3 END,
                active_slot=CASE WHEN $status IN (0,1) THEN 1 END,
                ended_at=CASE WHEN $status>=2 THEN 4 END, end_reason=CASE WHEN $status>=2 THEN 0 END
                WHERE id='arun'
            """;
        update.Parameters.AddWithValue("$status", (int)status);
        Assert.Equal(1, update.ExecuteNonQuery());
        var before = store.ReadSnapshot("c")!;
        bool Change() => store.PatchConversationSettings("c", new JsonObject { ["temperature"] = 1 }, 5,
            requireIdle: true, expected: before.Conversation, model: "next", systemPromptId: "a");
        if (Assert.Single(before.Runs).IsLive)
        {
            Assert.Throws<InvalidOperationException>(() => Change());
            Assert.ThrowsAny<InvalidOperationException>(() => store.TrashSync(Pair, "c"));
            Assert.Throws<InvalidOperationException>(() => store.EvictSync(Pair, "c", before.Conversation.DataChangedAt));
            Assert.Equal(before.Conversation, store.ReadChatHeader("c"));
        }
        else
        {
            Assert.True(Change());
            var changed = store.ReadChatHeader("c")!;
            Assert.Equal("next", changed.ModelId);
            Assert.Equal("a", changed.Payload.Element.GetProperty("systemPromptId").GetString());
            store.EvictSync(Pair, "c", changed.DataChangedAt);
            Assert.Null(store.ReadChatHeader("c"));
        }
        Assert.True(Assert.Single(store.ReadSnapshot("other")!.Runs).IsLive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IdleCheckDoesNotDecodeHistoricalRunPayloads(bool settings)
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteConversationSyncTests.Send(store, "c", "a");
        store.ShareSync(Pair, "c");
        using var raw = Open(path);
        Sql(raw, $"UPDATE runs SET payload='{Marker}' WHERE id='arun'");
        Assert.ThrowsAny<JsonException>(() => store.ReadSnapshot("c"));
        if (settings)
            Assert.True(store.PatchConversationSettings("c", new JsonObject(), 9, requireIdle: true));
        else
        {
            store.TrashSync(Pair, "c");
            Assert.Null(store.ReadChatHeader("c"));
        }
    }

    [Fact]
    public void EvictionRejectsBusyRootBeforeInspectingRunMedia()
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteConversationSyncTests.Send(store, "c", "a");
        store.ShareSync(Pair, "c");
        SqliteConversationSyncTests.Send(store, "c", "b", "aanswer", "arun", settle: false);
        var before = store.ReadChatHeader("c")!;
        using var raw = Open(path);
        Sql(raw, $"UPDATE runs SET payload='{Marker}' WHERE id='arun'");
        Assert.ThrowsAny<JsonException>(() => store.ReadSnapshot("c"));
        Assert.Throws<InvalidOperationException>(() => store.EvictSync(Pair, "c", before.DataChangedAt));
        Assert.Equal(before, store.ReadChatHeader("c"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToolReceiptRereadsOnlyTheCommittedModelAndRollsBackOnBadTarget(bool badTarget)
    {
        var path = DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        using var raw = Open(path);
        var before = store.ReadSnapshot("c")!;
        // The trigger fires after protocol and parent validation. It marks the target
        // to distinguish a fresh receipt from an in-memory copy of the original model.
        Sql(raw, $"""
            CREATE TRIGGER guard_receipt AFTER UPDATE OF current_pass ON runs BEGIN
                UPDATE messages SET payload=json_set(payload,'$.receipt',1) WHERE id='model';
                UPDATE messages SET payload='{Marker}' WHERE id='{(badTarget ? "model" : "user")}';
            END
            """);
        StoredMessage Continue() => store.ContinueToolGeneration(SqliteStorageCheckpointTests.Identity(), "model", "tool_a",
            new JsonObjectPayload("""{"segments":[{"type":"tool","toolCallId":"call"}]}"""),
            new JsonObjectPayload("""{"text":"continued"}"""),
            [new("result_a", "c", "tool_a", "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 12,
                payload: SqliteStorageCheckpointTests.Round()[1].Payload)], 12);
        if (badTarget)
        {
            Assert.ThrowsAny<JsonException>(() => Continue());
            var rolledBack = store.ReadSnapshot("c")!;
            Assert.Equal(before.Messages.ToArray(), rolledBack.Messages.ToArray());
            Assert.Equal(before.Runs.ToArray(), rolledBack.Runs.ToArray());
            Assert.Equal(before.Conversation, rolledBack.Conversation);
            return;
        }
        var receipt = Continue();
        Assert.Equal(1, receipt.Payload.Element.GetProperty("receipt").GetInt32());
        Assert.Equal("continued", receipt.Payload.Element.GetProperty("text").GetString());
        Assert.ThrowsAny<JsonException>(() => store.ReadSnapshot("c"));
        using var restore = raw.CreateCommand();
        restore.CommandText = "UPDATE messages SET payload=$original WHERE id='user'";
        restore.Parameters.AddWithValue("$original", before.Messages.Single(m => m.Id == "user").Payload.Json);
        Assert.Equal(1, restore.ExecuteNonQuery());
        Assert.Throws<InvalidOperationException>(() => Continue());
        var committed = store.ReadSnapshot("c")!;
        Assert.Equal(receipt, committed.Messages.Single(m => m.Id == "model"));
        Assert.Equal(1, Assert.Single(committed.Runs).CurrentPass);
        Assert.Equal(4, committed.Messages.Count);
    }
}
