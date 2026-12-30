using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteConversationActionsTests
{
    [Fact]
    public void RenameAndPinPreserveUnknownDataRecencyAndReopen()
    {
        string path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteStorageAdmissionTests.SeedConversation(path);
        var original = store.ReadSnapshot("c")!.Conversation;
        store.SetConversationPinned(original, true, 3);
        var pinned = store.ReadSnapshot("c")!.Conversation;
        Assert.True(pinned.Payload.Element.GetProperty("isPinned").GetBoolean());
        Assert.Equal("kept", pinned.Payload.Element.GetProperty("draft").GetString());
        Assert.Equal(original.LastUpdated, pinned.LastUpdated);
        Assert.Equal(3, pinned.DataChangedAt);
        store.RenameConversation(pinned, "renamed", 4);
        using var reopened = new SqliteConversationStore(path);
        var actual = reopened.ReadSnapshot("c")!.Conversation;
        Assert.Equal("renamed", actual.Title);
        Assert.Equal("saved-model", actual.ModelId);
        Assert.True(actual.Payload.Element.GetProperty("isPinned").GetBoolean());
        Assert.Equal(original.LastUpdated, actual.LastUpdated);
        store.SetConversationPinned(actual, false, 5);
        Assert.False(store.ReadSnapshot("c")!.Conversation.Payload.Element.GetProperty("isPinned").GetBoolean());
    }

    [Fact]
    public void StaleAndGeneratingTargetsRejectAllMutations()
    {
        string path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteStorageAdmissionTests.SeedConversation(path);
        var original = store.ReadSnapshot("c")!.Conversation;
        store.RenameConversation(original, "changed", 2);
        Assert.Throws<InvalidOperationException>(() => store.RenameConversation(original, "stale", 3));
        Assert.Throws<InvalidOperationException>(() => store.SetConversationPinned(original, true, 3));
        Assert.Throws<InvalidOperationException>(() => store.DeleteConversation(original));
        var live = store.AdmitGraph(SqliteStorageAdmissionTests.Input(), SqliteStorageAdmissionTests.Run(),
            SqliteStorageAdmissionTests.Messages(), SqliteStorageAdmissionTests.Selections(), null, 4, true).Conversation;
        Assert.Contains("c", store.ReadGeneratingConversations());
        Assert.Throws<InvalidOperationException>(() => store.RenameConversation(live, "busy", 5));
        Assert.Throws<InvalidOperationException>(() => store.SetConversationPinned(live, true, 5));
        Assert.Throws<InvalidOperationException>(() => store.DeleteConversation(live));
        Assert.Equal(live, store.ReadSnapshot("c")!.Conversation);
    }

    [Fact]
    public void CompoundEditRejectsStaleSettingsAndRollsBackOnWriteFailure()
    {
        string path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteStorageAdmissionTests.SeedConversation(path);
        using var peer = new SqliteConversationStore(path);
        var original = store.ReadChatHeader("c")!;
        var settings = store.ReadConversationSettings("c")!;
        Assert.True(peer.PatchConversationSettings("c", new() { ["future"] = "keep" }, 5));
        var updated = peer.ReadChatHeader("c")!;
        Assert.False(store.PatchConversationSettings("c", new(), 6,
            expected: original, model: "stale", expectedSettings: settings));
        Assert.Equal(updated, peer.ReadChatHeader("c"));

        using var raw = SqliteStorageSchemaTests.Open(path);
        SqliteStorageSchemaTests.Sql(raw, """
            CREATE TRIGGER block_model BEFORE UPDATE OF model_id ON conversations
            WHEN OLD.id='c' BEGIN SELECT RAISE(ABORT,'injected'); END
            """);
        Assert.Throws<SqliteException>(() => store.PatchConversationSettings("c", new() { ["topP"] = 1 }, 7,
            expected: updated, model: "new", systemPromptId: "p"));
        Assert.Equal(updated, peer.ReadChatHeader("c"));
        Assert.True(store.PatchConversationSettings("c", new() { ["topP"] = 1 }, 8));
        Assert.Equal(updated.ModelId, peer.ReadChatHeader("c")!.ModelId);
        Assert.Equal("keep", peer.ReadConversationSettings("c")!["future"]!.GetValue<string>());
    }

    [Fact]
    public void WholeConversationDeleteIsAtomicAndKeepsOtherGraph()
    {
        string path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SqliteStorageAdmissionTests.SeedConversation(path);
        store.AdmitGraph(SqliteStorageAdmissionTests.Input(), SqliteStorageAdmissionTests.Run(),
            SqliteStorageAdmissionTests.Messages(), SqliteStorageAdmissionTests.Selections(), null, 2, true);
        store.FinishRun(SqliteStorageAdmissionTests.Input(), RunStatus.Completed, RunEndReason.ModelCompleted,
            [new("model", StoredMessageStatus.Success, JsonObjectPayload.Empty)], 3, false);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "INSERT INTO conversations VALUES('other','retained',NULL,1,1,0,'{}')");
        var expected = store.ReadSnapshot("c")!.Conversation;
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER block_chat_delete BEFORE DELETE ON conversations WHEN OLD.id='c' BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => store.DeleteConversation(expected));
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
        Assert.Equal(2, store.ReadSnapshot("c")!.MessageSelections.Count);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER block_chat_delete");
        Assert.True(store.DeleteConversation(expected));
        Assert.False(store.DeleteConversation(expected));
        Assert.Null(store.ReadSnapshot("c"));
        Assert.Equal("retained", store.ReadSnapshot("other")!.Conversation.Title);
        using var reopened = new SqliteConversationStore(path);
        Assert.Null(reopened.ReadSnapshot("c"));
        Assert.Empty(reopened.ReadGeneratingConversations());
    }
}
