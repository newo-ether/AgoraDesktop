using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;
using WorkerContext = Agora.Execution.ExecutionContext;

namespace Agora.Runtime.Tests;

public sealed class ConversationExecutionPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedCheckpointDrainsBeforeTerminalAndLateContextNeverWrites(bool stop)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var contextReady = new TaskCompletionSource<WorkerContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? checkpoint = null;
        session.BeforeCheckpointWrite = () => { entered.Set(); release.Wait(); };
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            checkpoint = context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("partial"));
            contextReady.TrySetResult(context);
            if (stop)
            {
                try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
                catch (OperationCanceledException) { }
            }
            else await finish.Task;
            return ConversationExecutionAdmissionTests.Completed("final");
        }, TestContext.Current.CancellationToken);
        var context = await contextReady.Task.WaitAsync(TestContext.Current.CancellationToken);
        Task<ExecutionResult?>? stopping = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            if (stop) stopping = session.StopAsync(TestContext.Current.CancellationToken);
            else finish.TrySetResult();
            Assert.False(run!.Completion.IsCompleted);
        }
        finally { release.Set(); finish.TrySetResult(); }
        Assert.True(await checkpoint!);
        if (stopping is not null) Assert.True((await stopping)!.Persisted);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(stop ? RunStatus.Stopped : RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.False(await context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("late")));
        var model = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Assert.Equal(stop ? "partial" : "final", model.Payload.Element.GetProperty("text").GetString());
        Assert.Equal(stop ? StoredMessageStatus.Stopped : StoredMessageStatus.Success, model.Status);
    }

    [Fact]
    public async Task CheckpointsRemainOrderedAndOldContextCannotWriteNewRun()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        WorkerContext? old = null;
        var first = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            old = context;
            var one = context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("one"));
            var two = context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("two"));
            Assert.True(await one);
            Assert.True(await two);
            return ConversationExecutionAdmissionTests.Completed("done");
        }, TestContext.Current.CancellationToken);
        var firstResult = await first!.Completion;
        Assert.True(firstResult.Persisted);
        Assert.Equal(RunStatus.Completed, firstResult.Status);
        Assert.Null(firstResult.Error);
        var priorModel = store.ReadSnapshot("c")!.Messages.Single(m => m.Role == StoredMessageRole.Model);
        var second = await session.SendAsync(new DirectSendRequest("c", JsonObjectPayload.Empty, "model", priorModel.Id, first.Identity.RunId),
            async _ =>
            {
                Assert.False(await old!.CheckpointAsync(StoredMessageStatus.Thinking, Patch("wrong")));
                return ConversationExecutionAdmissionTests.Completed("new");
            }, TestContext.Current.CancellationToken);
        var secondResult = await second!.Completion;
        Assert.True(secondResult.Persisted);
        Assert.Equal(RunStatus.Completed, secondResult.Status);
        Assert.Null(secondResult.Error);
        Assert.Equal("done", store.ReadSnapshot("c")!.Messages.Single(m => m.Id == priorModel.Id).Payload.Element.GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExplicitRecoveryUsesRealSnapshotAndLeavesOtherConversationUntouched()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = SqliteStorageCheckpointTests.Create(path)) { }
        using var reopened = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(reopened);
        var session = host.OpenConversation("c");
        Assert.Equal(RunStatus.Active, reopened.FindRun("c", "r")!.Status);
        Assert.True(await session.RecoverAsync(new RunRecoverySnapshot("c", "r", 0, RunStatus.Active), TestContext.Current.CancellationToken));
        Assert.Equal(RunEndReason.ProcessRecovered, reopened.FindRun("c", "r")!.EndReason);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        var other = await host.OpenConversation("other").SendAsync(ConversationExecutionAdmissionTests.Request("other"),
            _ => Task.FromResult(ConversationExecutionAdmissionTests.Completed("other")), TestContext.Current.CancellationToken);
        Assert.True((await other!.Completion).Persisted);
        Assert.Equal(RunEndReason.ModelCompleted, reopened.FindRun("other", other.Identity.RunId)!.EndReason);
    }

    [Fact]
    public async Task RecoveryCannotTakeOverAnInstalledWorker()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async _ =>
        {
            ready.TrySetResult();
            await release.Task;
            return ConversationExecutionAdmissionTests.Completed("ok");
        }, TestContext.Current.CancellationToken);
        try
        {
            await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(await session.RecoverAsync(new RunRecoverySnapshot("c", run!.Identity.RunId, 0, RunStatus.Active), TestContext.Current.CancellationToken));
            Assert.Equal(RunStatus.Active, store.FindRun("c", run.Identity.RunId)!.Status);
        }
        finally { release.TrySetResult(); }
        Assert.True((await run!.Completion).Persisted);
    }

    [Fact]
    public async Task HostDisposalCancelsAndAwaitsActualWorkerThenAllowsCleanDatabaseReopen()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using (var store = new SqliteConversationStore(path))
        {
            var host = new RuntimeHost(store);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = await host.OpenConversation("c").SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
            {
                Assert.True(await context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("saved")));
                ready.TrySetResult();
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
                return ConversationExecutionAdmissionTests.Completed("bad");
            }, TestContext.Current.CancellationToken);
            await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
            await host.DisposeAsync();
            Assert.True((await run!.Completion).Persisted);
            Assert.Equal(RunStatus.Stopped, store.FindRun("c", run.Identity.RunId)!.Status);
            Assert.Throws<ObjectDisposedException>(() => host.OpenConversation("c"));
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.Equal(RunEndReason.UserStopped, Assert.Single(reopened.ReadSnapshot("c")!.Runs).EndReason);
    }

    [Fact]
    public async Task DisposalDuringInputCommitWaitsAndNeverLaunchesWorker()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        session.BeforeAdmissionCommit = () => { entered.Set(); release.Wait(); };
        bool launched = false;
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ =>
        {
            launched = true;
            return Task.FromResult(ConversationExecutionAdmissionTests.Completed("bad"));
        }, TestContext.Current.CancellationToken);
        Task? disposal = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            disposal = host.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
        }
        finally { release.Set(); }
        await disposal!;
        Assert.False(launched);
        Assert.True((await run!.Completion).Persisted);
    }

    [Fact]
    public async Task FailedPersistenceIsReportedByDisposalNotPretendedSuccessful()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        var host = new RuntimeHost(store);
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_terminal BEFORE UPDATE OF status ON runs WHEN NEW.status IN (2,3) BEGIN SELECT RAISE(ABORT,'injected'); END");
        var run = await host.OpenConversation("c").SendAsync(ConversationExecutionAdmissionTests.Request(),
            _ => Task.FromResult(ConversationExecutionAdmissionTests.Completed("final")), TestContext.Current.CancellationToken);
        Assert.False((await run!.Completion).Persisted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DisposeAsync().AsTask());
        Assert.True(store.FindRun("c", run.Identity.RunId)!.IsLive);
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_terminal");
    }

    [Fact]
    public async Task CheckpointFailureDoesNotPoisonLaterCheckpointAndWorkerCanReportItsError()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        session.BeforeCheckpointWrite = () => throw new IOException("injected checkpoint failure");
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            await Assert.ThrowsAsync<IOException>(() => context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("failed")));
            session.BeforeCheckpointWrite = null;
            Assert.True(await context.CheckpointAsync(StoredMessageStatus.Thinking, Patch("retained")));
            return ConversationExecutionAdmissionTests.Completed("final");
        }, TestContext.Current.CancellationToken);
        var result = await run!.Completion;
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task RecoveryFaultRollsBackAndShutdownStillClosesTheMailbox()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = SqliteStorageCheckpointTests.Create(path);
        var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_recover BEFORE UPDATE OF status ON runs WHEN NEW.status=3 BEGIN SELECT RAISE(ABORT,'injected'); END");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => session.RecoverAsync(
            new RunRecoverySnapshot("c", "r", 0, RunStatus.Active), TestContext.Current.CancellationToken));
        Assert.Equal(RunStatus.Active, store.FindRun("c", "r")!.Status);
        Assert.True(Assert.IsType<RunState.Recovering>(await session.ReadStateAsync()).FailureReported);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadStateAsync());
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_recover");
        await using var fresh = new RuntimeHost(store);
        Assert.True(await fresh.OpenConversation("c").RecoverAsync(new RunRecoverySnapshot("c", "r", 0, RunStatus.Active),
            TestContext.Current.CancellationToken));
    }

    private static JsonObjectPayload Patch(string text) => new(System.Text.Json.JsonSerializer.Serialize(new { text }));
}
