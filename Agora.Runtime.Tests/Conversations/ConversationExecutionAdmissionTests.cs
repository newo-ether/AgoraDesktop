using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using WorkerContext = Agora.Execution.ExecutionContext;

namespace Agora.Runtime.Tests;

public sealed class ConversationExecutionAdmissionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturningRunDoesNotAdmitItAndFailedCommitNeverStartsWorker(bool reject)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var token = TestContext.Current.CancellationToken;
        session.BeforeAdmissionCommit = () =>
        {
            entered.SetResult();
            release.Wait(token);
            if (reject) throw new IOException("before commit");
        };
        int launches = 0;
        var run = await session.SendAsync(Request(), _ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(Completed("immediate"));
        }, token);
        try
        {
            Assert.NotNull(run);
            await entered.Task.WaitAsync(token);
            Assert.False(run.Acceptance.IsCompleted);
            Assert.False(run.Completion.IsCompleted);
            Assert.Null(store.FindRun("c", run.Identity.RunId));
            Assert.Equal(0, Volatile.Read(ref launches));
        }
        finally { release.Set(); }
        Assert.Equal(!reject, await run.Acceptance.WaitAsync(token));
        if (reject)
        {
            await Assert.ThrowsAsync<IOException>(() => run.Completion);
            Assert.Null(store.ReadSnapshot("c"));
            Assert.Equal(0, launches);
        }
        else
        {
            Assert.True((await run.Completion.WaitAsync(token)).Persisted);
            Assert.Equal(RunStatus.Completed, store.FindRun("c", run.Identity.RunId)!.Status);
            Assert.Equal(1, launches);
        }
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task GraphIsDurableAndExactOwnerBoundBeforeWorkerAndFinalCompletionReleases()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var run = await session.SendAsync(Request(), async context =>
        {
            Assert.NotNull(store.FindRun("c", context.Identity.RunId));
            var active = Assert.IsType<RunState.Active>(await session.ReadStateAsync());
            Assert.Equal(context.Identity.RunIdentity(), active.Identity);
            Assert.Equal(2, store.ReadSnapshot("c")!.Messages.Count);
            return Completed("answer");
        }, TestContext.Current.CancellationToken);
        Assert.NotNull(run);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Null(result.Error);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        using var reopened = new SqliteConversationStore(path);
        var graph = reopened.ReadSnapshot("c")!;
        Assert.Equal(RunStatus.Completed, Assert.Single(graph.Runs).Status);
        Assert.Equal("answer", graph.Messages.Single(m => m.Role == StoredMessageRole.Model).Payload.Element.GetProperty("text").GetString());
    }

    [Fact]
    public async Task BusyDirectSendHasNoGraphOrWorkerAndSequentialRunGetsFreshIdentity()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int launches = 0;
        var first = await session.SendAsync(Request(), async _ =>
        {
            Interlocked.Increment(ref launches);
            entered.SetResult();
            await release.Task;
            return Completed("one");
        }, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var rejected = await session.SendAsync(Request(), _ => { launches++; return Task.FromResult(Completed("bad")); }, TestContext.Current.CancellationToken);
            Assert.Null(rejected);
            Assert.Single(store.ReadSnapshot("c")!.Runs);
            Assert.Equal(1, launches);
        }
        finally { release.TrySetResult(); }
        await first!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var prior = store.ReadSnapshot("c")!;
        var request = new DirectSendRequest("c", new JsonObjectPayload("{\"text\":\"next\"}"), "model",
            prior.Messages.Single(m => m.Role == StoredMessageRole.Model).Id, first.Identity.RunId);
        var second = await session.SendAsync(request, _ => Task.FromResult(Completed("two")), TestContext.Current.CancellationToken);
        Assert.NotNull(second);
        Assert.NotEqual(first.Identity.RunId, second.Identity.RunId);
        Assert.True(second.Identity.OwnerToken > first.Identity.OwnerToken);
        Assert.True((await second.Completion.WaitAsync(TestContext.Current.CancellationToken)).Persisted);
        Assert.Equal(2, store.ReadSnapshot("c")!.Runs.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerThrowOrNullOutcomeBecomesFailedDurableTerminal(bool nullOutcome)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var run = await session.SendAsync(Request(), _ => nullOutcome
            ? Task.FromResult<ExecutionOutcome>(null!) : throw new InvalidOperationException("injected"), TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Equal(RunEndReason.ProviderError, store.FindRun("c", run.Identity.RunId)!.EndReason);
        Assert.Equal(StoredMessageStatus.Error, store.ReadSnapshot("c")!.Messages[1].Status);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task AdmissionRollbackLeavesNoConversationOrWorkerAndReleasesUnboundClaim()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(store);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_model BEFORE INSERT ON messages WHEN NEW.role=1 BEGIN SELECT RAISE(ABORT,'injected'); END");
        bool launched = false;
        var session = host.OpenConversation("c");
        var run = await session.SendAsync(Request(), _ => { launched = true; return Task.FromResult(Completed("bad")); }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<SqliteException>(() => run!.Completion);
        Assert.False(await run!.Acceptance.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(launched);
        Assert.Null(store.ReadSnapshot("c"));
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_model");
    }

    [Fact]
    public async Task TerminalFailureRollsBackAndKeepsFinalizingOwnerOccupied()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(store);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_terminal BEFORE UPDATE OF status ON runs WHEN NEW.status=2 BEGIN SELECT RAISE(ABORT,'injected'); END");
        var session = host.OpenConversation("c");
        var run = await session.SendAsync(Request(), _ => Task.FromResult(Completed("final")), TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Persisted);
        Assert.IsType<SqliteException>(result.Error);
        Assert.IsType<RunState.Finalizing>(await session.ReadStateAsync());
        Assert.Equal(RunStatus.Active, store.FindRun("c", run.Identity.RunId)!.Status);
        Assert.Equal(StoredMessageStatus.Sending, store.ReadSnapshot("c")!.Messages[1].Status);
        Assert.Null(await session.SendAsync(Request(), _ => Task.FromResult(Completed("bad")), TestContext.Current.CancellationToken));
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_terminal");
        Assert.True((await session.StopAsync(TestContext.Current.CancellationToken))!.Persisted);
    }

    [Fact]
    public async Task DifferentConversationsExecuteIndependentlyAndInputCollectionsAreFrozen()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var edges = new List<BranchSelection>();
        var request = new DirectSendRequest("c", JsonObjectPayload.Empty, "model", newConversation:
            new StoredConversation("c", "title", null, 1, 1), conversationModelId: "model", expectedSelections: edges);
        edges.Add(new BranchSelection(null, "mutated"));
        Assert.Empty(request.ExpectedSelections!);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await host.OpenConversation("c").SendAsync(request, async _ => { await release.Task; return Completed("first"); }, TestContext.Current.CancellationToken);
        try
        {
            var other = await host.OpenConversation("other").SendAsync(Request("other"), _ => Task.FromResult(Completed("other")), TestContext.Current.CancellationToken);
            Assert.True((await other!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Persisted);
            Assert.False(first!.Completion.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.True((await first!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Persisted);
    }

    internal static DirectSendRequest Request(string conversation = "c") => new(conversation,
        new JsonObjectPayload("{\"text\":\"input\"}"), "model", newConversation:
            new StoredConversation(conversation, "new", null, 1, 1), conversationModelId: "model");
    internal static ExecutionOutcome Completed(string text) => new(RunStatus.Completed, RunEndReason.ModelCompleted,
        new JsonObjectPayload(System.Text.Json.JsonSerializer.Serialize(new { text })));
}
