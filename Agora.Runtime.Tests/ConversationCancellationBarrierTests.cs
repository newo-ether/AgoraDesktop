using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationCancellationBarrierTests
{
    [Fact]
    public async Task StopRetainsOwnershipUntilCancellationCallbacksFinishAfterWorkerUnwinds()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var ready = Signal(); var callbackEntered = Signal(); var workerExited = Signal();
        using var releaseCallback = new ManualResetEventSlim();
        CancellationTokenRegistration registration = default;
        var run = await session.SendAsync(ConversationExecutionAdmissionTests.Request(), async context =>
        {
            registration = context.CancellationToken.UnsafeRegister(_ =>
            {
                callbackEntered.TrySetResult();
                releaseCallback.Wait(deadline.Token);
            }, null);
            var pending = Task.Delay(Timeout.Infinite, context.CancellationToken);
            ready.TrySetResult();
            try { await pending; }
            catch (OperationCanceledException) { }
            workerExited.TrySetResult();
            return ConversationExecutionAdmissionTests.Completed("late completion");
        }, deadline.Token);
        Task<ExecutionResult?>? stopping = null;
        try
        {
            await ready.Task.WaitAsync(deadline.Token);
            stopping = session.StopAsync(deadline.Token);
            await callbackEntered.Task.WaitAsync(deadline.Token);
            await workerExited.Task.WaitAsync(deadline.Token);
            RunState current;
            do { current = await session.ReadStateAsync().WaitAsync(deadline.Token); }
            while (current is RunState.Stopping { PersistenceSettled: false });
            var state = Assert.IsType<RunState.Stopping>(current);
            Assert.False(state.CoroutineSettled);
            Assert.False(stopping.IsCompleted);
            Assert.False(run!.Completion.IsCompleted);
            Assert.Null(await session.SendAsync(ConversationExecutionAdmissionTests.Request(), _ =>
                Task.FromResult(ConversationExecutionAdmissionTests.Completed("must not overlap")), deadline.Token));
        }
        finally { releaseCallback.Set(); }
        Assert.True((await stopping!.WaitAsync(deadline.Token))!.Persisted);
        Assert.Equal(RunStatus.Stopped, (await run!.Completion.WaitAsync(deadline.Token)).Status);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
        await registration.DisposeAsync();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
