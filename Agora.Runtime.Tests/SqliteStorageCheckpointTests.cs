using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteStorageCheckpointTests
{
    [Fact]
    public void CheckpointChangesOnlyStreamingFieldsAndRetainsStructuralAndUnknownMetadata()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = Create(path);
        var before = store.ReadSnapshot("c")!.Messages.Single(m => m.Id == "model");
        var patch = new JsonObjectPayload("{\"text\":\"partial\",\"thoughts\":\"reason\",\"tokenCount\":12}");
        Assert.True(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, patch, 30));
        var snapshot = store.ReadSnapshot("c")!;
        var after = snapshot.Messages.Single(m => m.Id == "model");
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.ParentId, after.ParentId);
        Assert.Equal(before.RunSequence, after.RunSequence);
        Assert.Equal(before.Timestamp, after.Timestamp);
        Assert.Equal(before.ModelName, after.ModelName);
        Assert.Equal("opaque", after.Payload.Element.GetProperty("signature").GetString());
        Assert.Equal("partial", after.Payload.Element.GetProperty("text").GetString());
        Assert.Equal(StoredMessageStatus.Thinking, after.Status);
        Assert.Equal(30, snapshot.Runs[0].LastCheckpointAt);
        Assert.Equal(1, snapshot.Conversation.LastUpdated);
        Assert.Equal(30, snapshot.Conversation.DataChangedAt);
        Assert.Throws<ArgumentException>(() => store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking,
            new JsonObjectPayload("{\"signature\":\"replaced\"}"), 40));
        Assert.Throws<ArgumentException>(() => store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Success, patch, 40));
    }

    [Fact]
    public void MissingWrongPassForeignAndTerminalCheckpointsNeverResurrectOrOverwrite()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = Create(path);
        var patch = new JsonObjectPayload("{\"text\":\"must not persist\"}");
        Assert.False(store.UpdateCheckpoint(new RunEffectIdentity("c", 1, "r", 1, "checkpoint"), "model", StoredMessageStatus.Thinking, patch, 40));
        Assert.False(store.UpdateCheckpoint(new RunEffectIdentity("other", 1, "r", 0, "checkpoint"), "model", StoredMessageStatus.Thinking, patch, 40));
        Assert.False(store.UpdateCheckpoint(Identity(), "user", StoredMessageStatus.Thinking, patch, 40));
        Assert.False(store.UpdateCheckpoint(Identity(), "missing", StoredMessageStatus.Thinking, patch, 40));
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "UPDATE messages SET status=4 WHERE id='model'");
        Assert.False(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, patch, 40));
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DELETE FROM message_selections WHERE child_id='model'; DELETE FROM messages WHERE id='model'");
        Assert.False(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, patch, 40));
        Assert.Single(store.ReadSnapshot("c")!.Messages);
    }

    [Fact]
    public void ToolRoundAssignsSequencesAndExactReplayWorksEvenAfterTerminalization()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = Create(path);
        var committed = store.CommitToolRound(Identity(), Round(), 20);
        Assert.Equal(new long[] { 2, 3 }, committed.Select(m => m.RunSequence));
        Assert.Equal(committed, store.CommitToolRound(Identity(), Round(), 40));
        Assert.Equal(4, store.ReadSnapshot("c")!.Messages.Count);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "UPDATE runs SET status=2,active_slot=NULL,ended_at=30,end_reason=0 WHERE id='r'");
        Assert.Equal(committed, store.CommitToolRound(Identity(), Round(), 50));
        Assert.False(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, new JsonObjectPayload("{}"), 50));
        var wrong = Round();
        wrong[1] = new StoredMessage("result", "c", "tool", "r", 0, StoredMessageRole.User,
            StoredMessageStatus.Success, 10, payload: new JsonObjectPayload("{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"call\",\"toolResult\":\"changed\"}]}"));
        Assert.Throws<InvalidOperationException>(() => store.CommitToolRound(Identity(), wrong, 50));
    }

    [Fact]
    public void PartialReplayOrInsertFailureCannotLeaveHalfAToolRound()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = Create(path);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_result BEFORE INSERT ON messages WHEN NEW.id='result' BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => store.CommitToolRound(Identity(), Round(), 20));
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_result");
        store.CommitToolRound(Identity(), Round(), 20);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DELETE FROM messages WHERE id='result'");
        Assert.Throws<InvalidOperationException>(() => store.CommitToolRound(Identity(), Round(), 20));
        Assert.Equal(3, store.ReadSnapshot("c")!.Messages.Count);
    }

    [Fact]
    public void ToolRoundRequiresCurrentPassAndCompletePairedProtocol()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = Create(path);
        Assert.Throws<InvalidOperationException>(() => store.CommitToolRound(new RunEffectIdentity("c", 1, "r", 1, "commit"), Round(), 20));
        Assert.Throws<ArgumentException>(() => store.CommitToolRound(new RunEffectIdentity("other", 1, "r", 0, "commit"), Round(), 20));
        Assert.Throws<ArgumentException>(() => store.CommitToolRound(Identity(), [Round()[0]], 20));
        var mismatch = Round();
        mismatch[1] = new StoredMessage("result", "c", "tool", "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 10,
            payload: new JsonObjectPayload("{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"wrong\",\"toolResult\":\"ok\"}]}"));
        Assert.Throws<ArgumentException>(() => store.CommitToolRound(Identity(), mismatch, 20));
        Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
    }

    internal static SqliteConversationStore Create(string path)
    {
        var store = new SqliteConversationStore(path);
        SqliteStorageAdmissionTests.SeedConversation(path);
        store.AdmitGraph(SqliteStorageAdmissionTests.Input(), SqliteStorageAdmissionTests.Run(),
            SqliteStorageAdmissionTests.Messages(), SqliteStorageAdmissionTests.Selections(), null, 1, true);
        return store;
    }
    internal static RunEffectIdentity Identity() => new("c", 1, "r", 0, "commit");
    internal static StoredMessage[] Round() =>
    [
        new("tool", "c", "model", "r", 0, StoredMessageRole.Model, StoredMessageStatus.Success, 10,
            payload: new JsonObjectPayload("{\"segments\":[{\"type\":\"tool\",\"toolName\":\"test\",\"toolCallId\":\"call\",\"signature\":\"protected\"}],\"future\":true}")),
        new("result", "c", "tool", "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 10,
            payload: new JsonObjectPayload("{\"segments\":[{\"type\":\"tool\",\"toolCallId\":\"call\",\"toolResult\":\"ok\",\"toolState\":\"succeeded\"}]}"))
    ];
}
