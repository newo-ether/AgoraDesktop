using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteStorageSettlementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompletionDispositionIsAtomicAndSurvivesReopenAndReplay(bool intermediate)
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        var checkpoint = new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"final\"}"));
        using (var store = SqliteStorageCheckpointTests.Create(path))
        {
            using (var setup = SqliteStorageSchemaTests.Open(path))
                SqliteStorageSchemaTests.Sql(setup, """UPDATE runs SET payload='{"future":{"nested":42}}' WHERE id='r'""");
            Assert.True(store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, [checkpoint], 20,
                markConversationUnread: true, intermediate: intermediate));
            Assert.True(store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, [checkpoint], 25,
                markConversationUnread: false, intermediate: !intermediate));
        }
        using var reopened = new SqliteConversationStore(path);
        var row = Assert.Single(reopened.ReadRemoteSessions(new HashSet<string>(), TestContext.Current.CancellationToken,
            ids: new HashSet<string> { "c" }));
        Assert.Equal("r", row.Completed);
        Assert.Equal(intermediate, row.SilentCompletion);
        Assert.True(row.Conversation.HasUnreadGeneration);
        var run = Assert.Single(reopened.ReadSnapshot("c")!.Runs);
        Assert.Equal(20, run.EndedAt);
        Assert.Equal(42, run.Payload.Element.GetProperty("future").GetProperty("nested").GetInt32());
        Assert.Equal(intermediate, run.Payload.Element.TryGetProperty("silentCompletion", out _));
    }

    [Fact]
    public void AcknowledgingTheDisplayedResultPreservesOrderAndRejectsOlderSnapshots()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = SqliteStorageCheckpointTests.Create(path))
        {
            var checkpoint = new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"final\"}"));
            Assert.True(store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, [checkpoint], 20, true));
            var shown = Assert.Single(store.ReadConversations());
            var token = TestContext.Current.CancellationToken;
            Assert.False(store.MarkGenerationRead(new StoredConversation(shown.Id, shown.Title, shown.ModelId, shown.LastUpdated, 19, true), token));
            Assert.False(store.MarkGenerationRead(shown, new CancellationToken(canceled: true)));
            Assert.True(store.ReadSnapshot(shown.Id)!.Conversation.HasUnreadGeneration);
            Assert.True(store.MarkGenerationRead(shown, token));
            Assert.False(store.MarkGenerationRead(shown, token));
            var current = Assert.Single(store.ReadConversations());
            Assert.Equal(shown.LastUpdated, current.LastUpdated);
            Assert.Equal(shown.DataChangedAt, current.DataChangedAt);
            Assert.Equal(shown.Payload, current.Payload);
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.False(Assert.Single(reopened.ReadConversations()).HasUnreadGeneration);
    }

    [Theory]
    [InlineData(RunStatus.Completed, RunEndReason.ModelCompleted, StoredMessageStatus.Success)]
    [InlineData(RunStatus.Failed, RunEndReason.ProviderError, StoredMessageStatus.Error)]
    public void NaturalTerminalCheckpointAndRunCommitTogetherAndExactReplayIsReadOnly(RunStatus status,
        RunEndReason reason, StoredMessageStatus messageStatus)
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        var checkpoint = new StoredCheckpoint("model", messageStatus, new JsonObjectPayload("{\"text\":\"final\"}"));
        Assert.True(store.FinishRun(Identity(), status, reason, [checkpoint], 20, true));
        var snapshot = store.ReadSnapshot("c")!;
        Assert.Equal(status, snapshot.Runs[0].Status);
        Assert.Equal(reason, snapshot.Runs[0].EndReason);
        Assert.Equal(20, snapshot.Runs[0].EndedAt);
        Assert.True(snapshot.Conversation.HasUnreadGeneration);
        Assert.Equal(messageStatus, snapshot.Messages[1].Status);
        Assert.Equal("final", snapshot.Messages[1].Payload.Element.GetProperty("text").GetString());
        Assert.True(store.FinishRun(Identity(), status, reason, [checkpoint], 50, false));
        Assert.Equal(snapshot.Runs[0], store.ReadSnapshot("c")!.Runs[0]);
        Assert.Equal(20, store.ReadSnapshot("c")!.Conversation.DataChangedAt);
        Assert.False(store.FinishRun(Identity(), RunStatus.Stopped, RunEndReason.UserStopped, [], 60, false));
        Assert.False(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, new JsonObjectPayload("{}"), 60));
        var changed = new StoredCheckpoint("model", messageStatus, new JsonObjectPayload("{\"text\":\"changed\"}"));
        Assert.False(store.FinishRun(Identity(), status, reason, [changed], 60, false));
    }

    [Fact]
    public void StaleTerminalAndStopRequestsNeverWriteAndIncompleteNaturalFinishRollsBack()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        var before = store.ReadSnapshot("c")!;
        var checkpoint = new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"final\"}"));
        RunEffectIdentity[] stale = [new("other", 1, "r", 0, "finalize"), new("c", 1, "missing", 0, "finalize"),
            new("c", 1, "r", 1, "finalize")];
        foreach (var identity in stale)
        {
            Assert.False(store.MarkStopping(identity, 10));
            Assert.False(store.FinishRun(identity, RunStatus.Completed, RunEndReason.ModelCompleted, [checkpoint], 20, true));
        }
        Assert.Throws<InvalidOperationException>(() => store.FinishRun(Identity(), RunStatus.Completed,
            RunEndReason.ModelCompleted, [], 20, true));
        var after = store.ReadSnapshot("c")!;
        Assert.Equal(before.Conversation, after.Conversation);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Messages, after.Messages);
        Assert.Equal(before.MessageSelections, after.MessageSelections);
        Assert.Equal(before.RunSelections, after.RunSelections);
    }

    [Fact]
    public void StopTerminalizesOnlyItsRowsAndPreservesIndependentBackgroundTools()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        var patch = new JsonObjectPayload("{\"segments\":[{\"type\":\"tool\",\"toolState\":\"running\",\"future\":1},{\"type\":\"tool\",\"toolState\":\"background_running\",\"jobId\":\"j\"}],\"text\":\"partial\"}");
        Assert.True(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.ToolCalling, patch, 5));
        Assert.True(store.MarkStopping(Identity(), 10));
        Assert.False(store.MarkStopping(Identity(), 11));
        Assert.False(store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, [], 12, true));
        Assert.True(store.FinishRun(Identity(), RunStatus.Stopped, RunEndReason.UserStopped, [], 20, false));
        var snapshot = store.ReadSnapshot("c")!;
        Assert.Equal(RunStatus.Stopped, snapshot.Runs[0].Status);
        Assert.Equal(10, snapshot.Runs[0].StopRequestedAt);
        Assert.False(snapshot.Conversation.HasUnreadGeneration);
        Assert.Equal(StoredMessageStatus.Success, snapshot.Messages[0].Status);
        var model = snapshot.Messages[1];
        Assert.Equal(StoredMessageStatus.Stopped, model.Status);
        Assert.Equal("opaque", model.Payload.Element.GetProperty("signature").GetString());
        var segments = model.Payload.Element.GetProperty("segments");
        Assert.Equal("stopped", segments[0].GetProperty("toolState").GetString());
        Assert.Equal(1, segments[0].GetProperty("future").GetInt32());
        Assert.Equal("background_running", segments[1].GetProperty("toolState").GetString());
        Assert.Equal("j", segments[1].GetProperty("jobId").GetString());
        Assert.False(store.MarkStopping(Identity(), 30));
        Assert.False(store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"late\"}"))], 30, true));
        Assert.False(store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking, new JsonObjectPayload("{\"text\":\"late\"}"), 30));
        Assert.Throws<InvalidOperationException>(() => store.CommitToolRound(Identity(), SqliteStorageCheckpointTests.Round(), 30));
        Assert.True(store.FinishRun(Identity(), RunStatus.Stopped, RunEndReason.UserStopped, [], 40, true));
        var replayed = store.ReadSnapshot("c")!;
        Assert.Equal(snapshot.Conversation, replayed.Conversation);
        Assert.Equal(snapshot.Runs, replayed.Runs);
        Assert.Equal(snapshot.Messages, replayed.Messages);
    }

    [Fact]
    public void TerminalWriteFailureRollsBackEarlierMessageCheckpoint()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_terminal BEFORE UPDATE OF status ON runs WHEN NEW.status=2 BEGIN SELECT RAISE(ABORT,'injected'); END");
        var checkpoint = new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"final\"}"));
        Assert.Throws<SqliteException>(() => store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, [checkpoint], 20, true));
        var snapshot = store.ReadSnapshot("c")!;
        Assert.Equal(RunStatus.Active, snapshot.Runs[0].Status);
        Assert.Equal(StoredMessageStatus.Sending, snapshot.Messages[1].Status);
        Assert.Equal("", snapshot.Messages[1].Payload.Element.GetProperty("text").GetString());
        Assert.False(snapshot.Conversation.HasUnreadGeneration);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_terminal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryRequiresExactSelectedSnapshotAndNeverChangesOtherConversation(bool stopping)
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = SqliteStorageCheckpointTests.Create(path))
        {
            using (var raw = SqliteStorageSchemaTests.Open(path))
            {
                SqliteStorageSchemaTests.Sql(raw, "INSERT INTO conversations VALUES('other','untouched',NULL,1,1,0,'{}')");
                SqliteStorageSchemaTests.Sql(raw, "INSERT INTO runs VALUES('other-run','other',NULL,0,0,1,1,NULL,NULL,NULL,1,'{}')");
                SqliteStorageSchemaTests.Sql(raw, "INSERT INTO messages VALUES('other-model','other',NULL,'other-run',0,NULL,1,1,1,NULL,'{}')");
                SqliteStorageSchemaTests.Sql(raw, "INSERT INTO runs VALUES('terminal','c',NULL,2,0,1,1,NULL,2,0,NULL,'{}')");
                SqliteStorageSchemaTests.Sql(raw, "INSERT INTO run_selections VALUES('c','r','terminal')");
            }
            store.UpdateCheckpoint(Identity(), "model", StoredMessageStatus.Thinking,
                new JsonObjectPayload("{\"text\":\"retained\",\"segments\":[{\"type\":\"tool\",\"toolState\":\"calling\"},{\"type\":\"tool\",\"toolState\":\"background_running\"}]}"), 3);
            if (stopping) Assert.True(store.MarkStopping(Identity(), 4));
        }
        using var reopened = new SqliteConversationStore(path);
        var beforeOther = reopened.ReadSnapshot("other")!;
        var expected = new RunRecoverySnapshot("c", "r", 0, stopping ? RunStatus.Stopping : RunStatus.Active);
        Assert.False(reopened.Recovery.RecoverOrphan(new RunRecoverySnapshot("c", "r", 1, expected.Status), 20));
        Assert.False(reopened.Recovery.RecoverOrphan(new RunRecoverySnapshot("c", "missing", 0, expected.Status), 20));
        Assert.False(reopened.Recovery.RecoverOrphan(new RunRecoverySnapshot("c", "r", 0, stopping ? RunStatus.Active : RunStatus.Stopping), 20));
        Assert.True(reopened.Recovery.RecoverOrphan(expected, 20));
        Assert.False(reopened.Recovery.RecoverOrphan(expected, 30));
        var after = reopened.ReadSnapshot("c")!;
        var recovered = after.Runs.Single(r => r.Id == "r");
        Assert.Equal(RunStatus.Stopped, recovered.Status);
        Assert.Equal(RunEndReason.ProcessRecovered, recovered.EndReason);
        Assert.Equal(RunEndReason.ModelCompleted, after.Runs.Single(r => r.Id == "terminal").EndReason);
        Assert.DoesNotContain(after.RunSelections, edge => edge.ParentId == "r");
        var model = after.Messages.Single(m => m.Id == "model");
        Assert.Equal(StoredMessageStatus.Stopped, model.Status);
        Assert.Equal("retained", model.Payload.Element.GetProperty("text").GetString());
        Assert.Equal("background_running", model.Payload.Element.GetProperty("segments")[1].GetProperty("toolState").GetString());
        Assert.Equal(beforeOther.Runs, reopened.ReadSnapshot("other")!.Runs);
        Assert.Equal(beforeOther.Messages, reopened.ReadSnapshot("other")!.Messages);
        Assert.Equal(beforeOther.Conversation, reopened.ReadSnapshot("other")!.Conversation);
    }

    [Fact]
    public void MissingTerminalTargetAndRecoveryFailureLeaveAllRowsUnchanged()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        Assert.Throws<InvalidOperationException>(() => store.FinishRun(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint("missing", StoredMessageStatus.Success, JsonObjectPayload.Empty)], 20, true));
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_recover BEFORE UPDATE OF status ON runs WHEN NEW.status=3 BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => store.Recovery.RecoverOrphan(new RunRecoverySnapshot("c", "r", 0, RunStatus.Active), 20));
        Assert.Equal(RunStatus.Active, store.FindRun("c", "r")!.Status);
        Assert.Equal(StoredMessageStatus.Sending, store.ReadSnapshot("c")!.Messages[1].Status);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_recover");
    }

    [Fact]
    public void ReducerEffectsDriveRealAdmissionTerminalPersistenceAndBarrierRelease()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        var input = SqliteStorageAdmissionTests.Input();
        var accepted = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"), new ConversationCommand.SendRequested(input));
        var persist = Assert.IsType<RunEffect.PersistAcceptedInput>(Assert.Single(accepted.Effects));
        store.AdmitGraph(persist.Identity, SqliteStorageAdmissionTests.Run(), SqliteStorageAdmissionTests.Messages(),
            SqliteStorageAdmissionTests.Selections(), "model", 1, true, new StoredConversation("c", "new", null, 1, 1));
        var active = ConversationRuntimeReducer.Reduce(accepted.NewState, new ConversationCommand.InputPersisted(input));
        var final = ConversationRuntimeReducer.Reduce(active.NewState,
            new ConversationCommand.FinalizationRequested(Identity(), RunStatus.Completed, RunEndReason.ModelCompleted, true));
        var effect = Assert.IsType<RunEffect.FinalizeRun>(Assert.Single(final.Effects));
        bool success = store.FinishRun(effect.Identity, effect.Status, effect.Reason,
            [new StoredCheckpoint("model", StoredMessageStatus.Success, new JsonObjectPayload("{\"text\":\"answer\"}"))], 20, effect.MarkConversationUnread);
        var persisted = ConversationRuntimeReducer.Reduce(final.NewState, new ConversationCommand.FinalizationCompleted(effect.Identity, success));
        Assert.Empty(persisted.Effects);
        var released = ConversationRuntimeReducer.Reduce(persisted.NewState, new ConversationCommand.CoroutineSettled(input.RunIdentity()));
        Assert.Equal(new RunState.Idle("c"), released.NewState);
        Assert.IsType<RunEffect.ReleaseSlot>(Assert.Single(released.Effects));
        Assert.Equal(RunStatus.Completed, store.FindRun("c", "r")!.Status);
    }

    private static RunEffectIdentity Identity() => new("c", 1, "r", 0, "finalize");
}
