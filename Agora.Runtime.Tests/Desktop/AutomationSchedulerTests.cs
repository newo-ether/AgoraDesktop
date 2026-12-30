using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AutomationSchedulerTests
{
    private static AutomationScheduler Create(object gate)
    {
        var store = new AutomationStore(DesktopRuntimeTests.Paths().Root);
        store.SaveTask(new("failed", "Task", "prompt", "* * * * *", null, "model", "", "UTC", true),
            DateTimeOffset.UtcNow);
        return new(store, gate, TimeProvider.System,
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException());
    }

    [Fact]
    public async Task StopRejectsNewWorkAndDrainsBothPendingAdmissionAndRunningWork()
    {
        var gate = new object();
        var scheduler = Create(gate);
        var admission = new TaskCompletionSource<Task?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        int calls = 0;
        Task<Task?> Begin()
        {
            Assert.False(Monitor.IsEntered(gate));
            Interlocked.Increment(ref calls);
            return admission.Task;
        }

        var first = scheduler.LaunchAutomationAsync("task:a", Begin);
        Assert.True(scheduler.HasRuns);
        await scheduler.LaunchAutomationAsync("task:a", Begin).WaitAsync(token);
        await scheduler.LaunchAutomationAsync("loop:b", () => Task.FromResult<Task?>(running.Task));
        await scheduler.LaunchAutomationAsync("task:c", Begin).WaitAsync(token);
        Assert.Equal(1, calls);

        await scheduler.StopAutomationPumpAsync();
        Assert.True(scheduler.Token.IsCancellationRequested);
        var drain = scheduler.AwaitAutomationAsync();
        Assert.False(drain.IsCompleted);
        admission.SetResult(null);
        await first.WaitAsync(token);
        Assert.True(scheduler.HasRuns);
        Assert.False(drain.IsCompleted);
        await scheduler.LaunchAutomationAsync("task:a", Begin);
        Assert.Equal(1, calls);
        running.SetResult();
        await drain.WaitAsync(token);
        Assert.False(scheduler.HasRuns);
    }

    [Fact]
    public async Task FailedManualAdmissionReleasesKeyAndIsolatesAThrowingObserver()
    {
        var gate = new object();
        var scheduler = Create(gate);
        bool observerOutsideGate = false;
        scheduler.AutomationFailed += _ =>
        {
            observerOutsideGate = !Monitor.IsEntered(gate);
            throw new InvalidOperationException("detached");
        };
        await Assert.ThrowsAsync<IOException>(() => scheduler.LaunchAutomationAsync("task:failed",
            () => throw new IOException("admission failed"), manual: true));
        Assert.True(observerOutsideGate);
        Assert.Equal(nameof(IOException), scheduler.AutomationError);
        Assert.False(scheduler.HasRuns);

        bool retried = false;
        await scheduler.LaunchAutomationAsync("task:failed", () =>
        {
            retried = true;
            return Task.FromResult<Task?>(null);
        });
        Assert.True(retried);
        await scheduler.StopAutomationPumpAsync();
        await scheduler.AwaitAutomationAsync();
    }
}
