using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteStorageAdmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingAdmissionPreservesPreferenceAndHonorsRecencyPolicy(bool touch)
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SeedConversation(path);
        var receipt = store.AdmitGraph(Input(), Run(), Messages(), Selections(), null, 20, touch);
        Assert.Equal("saved-model", receipt.Conversation.ModelId);
        Assert.Equal(touch ? 20L : 1L, receipt.Conversation.LastUpdated);
        Assert.Equal(20, receipt.Conversation.DataChangedAt);
        Assert.Equal("kept", receipt.Conversation.Payload.Element.GetProperty("draft").GetString());
        Assert.Equal("message-model", receipt.Messages.Single(m => m.Id == "model").ModelName);
        Assert.Equal(Run(), Assert.Single(receipt.Runs));
        Assert.Equal(Run(), store.FindRun("c", "r"));
        Assert.Null(store.FindRun("other", "r"));
        Assert.Equal<BranchSelection>(Selections(), receipt.MessageSelections);
        Assert.Equal(new BranchSelection(null, "r"), Assert.Single(receipt.RunSelections));
        using var reopened = new SqliteConversationStore(path);
        Assert.Equal(receipt.Messages, reopened.ReadSnapshot("c")!.Messages);
    }

    [Fact]
    public void NewConversationGraphAndSelectedModelCommitTogether()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        var conversation = new StoredConversation("c", "new", null, 1, 1,
            payload: new JsonObjectPayload("{\"systemPromptId\":\"p\",\"future\":true}"));
        var receipt = store.AdmitGraph(Input(), Run(), Messages(), Selections(), "selected", 50, true, conversation);
        Assert.Equal("selected", receipt.Conversation.ModelId);
        Assert.Equal(50, receipt.Conversation.LastUpdated);
        Assert.Equal(2, receipt.Messages.Count);
        Assert.True(receipt.Conversation.Payload.Element.GetProperty("future").GetBoolean());
        Assert.Equal(StoredMessageRole.User, receipt.Messages[0].Role);
        Assert.Equal(StoredMessageStatus.Sending, receipt.Messages[1].Status);
        Assert.Throws<InvalidOperationException>(() => store.AdmitGraph(Input(), Run(), Messages(), Selections(), "selected", 50, true, conversation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureAfterFirstInsertRollsBackWholeGraphIncludingNewConversation(bool createConversation)
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        if (!createConversation) SeedConversation(path);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_model BEFORE INSERT ON messages WHEN NEW.id='model' BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<SqliteException>(() => store.AdmitGraph(Input(), Run(), Messages(), Selections(), "selected", 20, true,
            createConversation ? new StoredConversation("c", "new", null, 1, 1) : null));
        Assert.Null(store.FindRun("c", "r"));
        var snapshot = store.ReadSnapshot("c");
        if (createConversation) Assert.Null(snapshot);
        else
        {
            Assert.NotNull(snapshot);
            Assert.Empty(snapshot.Runs);
            Assert.Empty(snapshot.Messages);
            Assert.Empty(snapshot.MessageSelections);
            Assert.Equal("saved-model", snapshot.Conversation.ModelId);
            Assert.Equal(1, snapshot.Conversation.LastUpdated);
        }
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_model");
    }

    [Fact]
    public async Task TwoIndependentConnectionsCanAdmitOnlyOneLiveRun()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var first = new SqliteConversationStore(path);
        using var second = new SqliteConversationStore(path);
        SeedConversation(path);
        using var ready = new CountdownEvent(2);
        using var start = new ManualResetEventSlim();
        Task<Exception?> Attempt(SqliteConversationStore store, string runId) => Task.Run(() =>
        {
            ready.Signal();
            start.Wait();
            try
            {
                store.AdmitGraph(Input(runId), Run(runId), Messages(runId), Selections(runId), "selected", 20, true);
                return null;
            }
            catch (Exception error) { return error; }
        });
        var a = Attempt(first, "a");
        var b = Attempt(second, "b");
        bool bothReady;
        try { bothReady = ready.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); }
        finally { start.Set(); }
        var outcomes = await Task.WhenAll(a, b);
        Assert.True(bothReady);
        Assert.Single(outcomes, error => error is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(outcomes, error => error is not null));
        var snapshot = first.ReadSnapshot("c")!;
        Assert.Single(snapshot.Runs);
        Assert.Equal(2, snapshot.Messages.Count);
    }

    [Fact]
    public void ParentSelectionDriftAndCrossConversationIdentityFailWithoutWrites()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SeedConversation(path);
        Assert.Throws<InvalidOperationException>(() => store.AdmitGraph(Input(), Run(), Messages(), Selections(), null, 2, true,
            expectedSelections: [new BranchSelection(null, "missing")]));
        var missingParent = Messages().ToArray();
        missingParent[0] = new StoredMessage("user", "c", "missing", "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1);
        Assert.Throws<InvalidOperationException>(() => store.AdmitGraph(Input(), Run(), missingParent, Selections(), null, 2, true));
        var cyclic = new[]
        {
            new StoredMessage("user", "c", "model", "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1),
            new StoredMessage("model", "c", "user", "r", 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 1)
        };
        Assert.Throws<InvalidOperationException>(() => store.AdmitGraph(Input(), Run(), cyclic, [], null, 2, true));
        Assert.Throws<ArgumentException>(() => store.AdmitGraph(new RunEffectIdentity("other", 1, "r", 0, "input"), Run(), Messages(), [], null, 2, true));
        Assert.Throws<ArgumentException>(() => store.AdmitGraph(Input(), Run(), Messages(), [new BranchSelection("wrong", "user")], null, 2, true));
        Assert.Empty(store.ReadSnapshot("c")!.Runs);
    }

    [Fact]
    public void TerminalIdentityIsNeverReusedAndChildAdmissionSelectsExactRunEdge()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        SeedConversation(path);
        store.AdmitGraph(Input(), Run(), Messages(), Selections(), null, 2, true);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "UPDATE runs SET status=2,active_slot=NULL,ended_at=3,end_reason=0 WHERE id='r'; UPDATE messages SET status=4 WHERE id='model'");
        Assert.Throws<InvalidOperationException>(() => store.AdmitGraph(Input(), Run(), Messages(), Selections(), null, 4, true));
        var nextRun = new StoredRun("next", "c", "r", RunStatus.Active, 0, 4, 4);
        StoredMessage[] nextMessages = [new("next-user", "c", "model", "next", 0, StoredMessageRole.User, StoredMessageStatus.Success, 4),
            new("next-model", "c", "next-user", "next", 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 4)];
        var receipt = store.AdmitGraph(Input("next"), nextRun, nextMessages,
            [new BranchSelection("model", "next-user"), new BranchSelection("next-user", "next-model")], "new-model", 4, true);
        Assert.Equal(2, receipt.Runs.Count);
        Assert.Contains(new BranchSelection("r", "next"), receipt.RunSelections);
        Assert.Equal("new-model", receipt.Conversation.ModelId);
    }

    [Fact]
    public void LightweightCommitMatchesFullReceiptAndRejectsStalePathWithoutMutation()
    {
        static DurableGraphSnapshot Admit(bool full)
        {
            var path = SqliteStorageSchemaTests.DatabasePath();
            using var store = new SqliteConversationStore(path);
            SeedConversation(path);
            var initial = store.AdmitGraph(Input(), Run(), Messages(), Selections(), null, 2, true);
            using (var raw = SqliteStorageSchemaTests.Open(path))
                SqliteStorageSchemaTests.Sql(raw, "UPDATE runs SET status=2,active_slot=NULL,ended_at=3,end_reason=0 WHERE id='r'; UPDATE messages SET status=4 WHERE id='model'");
            var next = new StoredRun("next", "c", "r", RunStatus.Active, 0, 4, 4);
            StoredMessage[] rows = [
                new("a", "c", "model", "next", 0, StoredMessageRole.User, StoredMessageStatus.Success, 4),
                new("b", "c", "a", "next", 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 4)
            ];
            BranchSelection[] edges = [new("model", "a"), new("a", "b")];
            Assert.Throws<InvalidOperationException>(() => store.CommitAdmission(
                Input("next"), next, rows, edges, "changed", 5, true, null, [], null));
            Assert.Null(store.FindRun("c", "next"));
            Assert.Equal(initial.Conversation, store.ReadSnapshot("c")!.Conversation);
            if (full)
                return store.AdmitGraph(Input("next"), next, rows, edges, "model", 6, false,
                    expectedSelections: initial.MessageSelections);
            store.CommitAdmission(Input("next"), next, rows, edges, "model", 6, false, null, initial.MessageSelections, null);
            return store.ReadSnapshot("c")!;
        }
        var expected = Admit(true);
        var actual = Admit(false);
        Assert.Equal(expected.Conversation, actual.Conversation);
        Assert.Equal(expected.Messages, actual.Messages);
        Assert.Equal(expected.Runs, actual.Runs);
        Assert.Equal(expected.MessageSelections, actual.MessageSelections);
        Assert.Equal(expected.RunSelections, actual.RunSelections);
    }

    internal static void SeedConversation(string path)
    {
        using var raw = SqliteStorageSchemaTests.Open(path);
        SqliteStorageSchemaTests.Sql(raw, "INSERT INTO conversations VALUES('c','title','saved-model',1,1,0,'{\"draft\":\"kept\"}')");
    }
    internal static RunEffectIdentity Input(string run = "r") => new("c", 1, run, 0, "input");
    internal static StoredRun Run(string run = "r") => new(run, "c", null, RunStatus.Active, 0, 1, 1);
    internal static StoredMessage[] Messages(string run = "r")
    {
        var prefix = run == "r" ? "" : run;
        return [new(prefix + "user", "c", null, run, 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
                consumedAtPass: 0, payload: new JsonObjectPayload("{\"text\":\"input\"}")),
            new(prefix + "model", "c", prefix + "user", run, 1, StoredMessageRole.Model, StoredMessageStatus.Sending, 1,
                "message-model", payload: new JsonObjectPayload("{\"text\":\"\",\"signature\":\"opaque\"}"))];
    }
    internal static BranchSelection[] Selections(string run = "r")
    {
        var prefix = run == "r" ? "" : run;
        return [new(null, prefix + "user"), new(prefix + "user", prefix + "model")];
    }
}
