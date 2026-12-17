using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationExecutionStopTests
{
    [Fact]
    public async Task StopCancelsOnlyItsWorkerAndWaitsForItsFinallyBarrier()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = Signal();
        var cancelled = Signal();
        var release = Signal();
        var otherRelease = Signal();
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); }
            await release.Task;
            return ConversationExecutionAdmissionTests.Completed("late");
        }, TestContext.Current.CancellationToken);
        var other = await host.OpenConversation("other").SendAsync(ConversationExecutionAdmissionTests.Request("other"),
            async context => { await otherRelease.Task; Assert.False(context.CancellationToken.IsCancellationRequested); return ConversationExecutionAdmissionTests.Completed("ok"); },
            TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var stopping = session.StopAsync(TestContext.Current.CancellationToken);
            await cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(stopping.IsCompleted);
            Assert.False(other!.Completion.IsCompleted);
            release.TrySetResult();
            Assert.True((await stopping)!.Persisted);
            Assert.Equal(RunStatus.Stopped, (await run!.Completion).Status);
            Assert.Equal(RunStatus.Stopped, store.FindRun("c", run.Identity.RunId)!.Status);
            Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        }
        finally { release.TrySetResult(); otherRelease.TrySetResult(); }
        Assert.True((await other!.Completion).Persisted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringCommitAndUncertainCommittedReplyNeverLaunchWorker(bool throwAfterCommit)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        session.AfterAdmissionCommit = () =>
        {
            entered.Set();
            release.Wait();
            if (throwAfterCommit) throw new IOException("injected uncertain response");
        };
        bool launched = false;
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ =>
        {
            launched = true;
            return Task.FromResult(ConversationExecutionAdmissionTests.Completed("bad"));
        }, TestContext.Current.CancellationToken);
        Task<ExecutionResult?>? stopped = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.NotNull(store.FindRun("c", run!.Identity.RunId));
            if (!throwAfterCommit)
            {
                stopped = session.StopAsync(TestContext.Current.CancellationToken);
                Assert.IsType<RunState.Stopping>(await session.ReadStateAsync());
                Assert.False(stopped.IsCompleted);
            }
        }
        finally { release.Set(); }
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        if (stopped is not null) Assert.True((await stopped)!.Persisted);
        Assert.Equal(RunStatus.Stopped, result.Status);
        Assert.True(result.Persisted);
        Assert.False(launched);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task CallerCancellationDuringCommitTerminalizesDurableInputWithoutLaunching()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        session.BeforeAdmissionCommit = () => { entered.Set(); release.Wait(); };
        bool launched = false;
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ =>
        {
            launched = true;
            return Task.FromResult(ConversationExecutionAdmissionTests.Completed("bad"));
        }, caller.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            caller.Cancel();
            Assert.IsType<RunState.Stopping>(await session.ReadStateAsync());
        }
        finally { release.Set(); }
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Stopped, result.Status);
        Assert.False(launched);
        Assert.Equal(RunEndReason.UserStopped, store.FindRun("c", run.Identity.RunId)!.EndReason);
    }

    [Fact]
    public async Task StopFailureKeepsSlotAndExplicitStopRetriesOnlyAfterAcknowledgedFailure()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(path);
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = Signal();
        using (var raw = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fail_stop BEFORE UPDATE OF status ON runs WHEN NEW.status=3 BEGIN SELECT RAISE(ABORT,'injected'); END");
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
            return ConversationExecutionAdmissionTests.Completed("bad");
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var failed = await session.StopAsync(TestContext.Current.CancellationToken);
        Assert.False(failed!.Persisted);
        Assert.IsType<SqliteException>(failed.Error);
        Assert.True(Assert.IsType<RunState.Stopping>(await session.ReadStateAsync()).PersistenceFailureReported);
        Assert.False((await run!.Completion).Persisted);
        Assert.Null(await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ => Task.FromResult(ConversationExecutionAdmissionTests.Completed("bad")), TestContext.Current.CancellationToken));
        using (var raw = SqliteStorageSchemaTests.Open(path)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_stop");
        var retried = await session.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(retried!.Persisted);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        Assert.Null(await session.StopAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RollbackAfterPrebindStopReleasesWithoutCreatingOrphan()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        session.BeforeAdmissionCommit = () => { entered.Set(); release.Wait(); throw new IOException("injected"); };
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ => throw new InvalidOperationException("must not launch"), TestContext.Current.CancellationToken);
        Task<ExecutionResult?>? stopping = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            stopping = session.StopAsync(TestContext.Current.CancellationToken);
            Assert.IsType<RunState.Stopping>(await session.ReadStateAsync());
        }
        finally { release.Set(); }
        await Assert.ThrowsAsync<IOException>(() => run!.Completion);
        await Assert.ThrowsAsync<IOException>(() => stopping!);
        Assert.Null(store.ReadSnapshot("c"));
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
