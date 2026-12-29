using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AgentLimitTests
{
    [Fact]
    public async Task IndependentSlidersMergeWhileStaleOrOutOfRangeChangesDoNotPublish()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var settings = ((IAgentSettings)runtime).Limits;
        runtime.SetAgentLimits(12, 3);
        var displayed = settings.Read();
        var token = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(Task.Run(() => settings.ChangeTotal(displayed, 8), token),
            Task.Run(() => settings.ChangeConcurrent(displayed, 5), token));
        Assert.All(results, Assert.NotNull);
        Assert.Equal(new AgentLimits(8, 5), settings.Read());
        var saved = runtime.Settings.Read();
        Assert.Null(settings.ChangeTotal(displayed, 16));
        Assert.Null(settings.ChangeConcurrent(displayed, 2));
        Assert.Same(saved, runtime.Settings.Read());
        displayed = settings.Read();
        runtime.SetAgentLimits(6, 5);
        Assert.Null(settings.ChangeConcurrent(displayed, 7));
        Assert.Equal(6, runtime.SubagentTotal);
        Assert.Equal(5, runtime.SubagentConcurrent);
        Assert.Equal(new AgentLimits(2, 2), settings.ChangeTotal(settings.Read(), 2));
        runtime.SetAgentLimits(99, -1);
        Assert.Equal(new AgentLimits(16, 1), settings.Read());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABlockedLimitReadHoldsNoCapacityLockAndRereadsAfterPulse(bool reserve)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        int reads = 0;
        var capacity = new AgentCapacity(() =>
        {
            var call = Interlocked.Increment(ref reads);
            if (call == 2)
            {
                entered.TrySetResult();
                resume.Wait(token);
                return reserve ? 2 : 1;
            }
            return reserve ? 1 : 2;
        });
        Assert.True(capacity.Reserve("parent", "first"));
        var admission = Task.Run(async () =>
        {
            if (reserve) Assert.Throws<InvalidOperationException>(() => capacity.Reserve("parent", "second"));
            else await capacity.EnterAsync("parent", "second", token);
        }, token);
        try
        {
            await entered.Task.WaitAsync(token);
            await Task.Run(capacity.Pulse, token).WaitAsync(token);
        }
        finally { resume.Set(); }
        await admission.WaitAsync(token);
        Assert.Equal(3, reads);
        Assert.Equal(!reserve, capacity.Snapshot().Contains("second"));
    }

    [Fact]
    public async Task PublishingALimitWakesWaitingWorkersWithoutStoppingCurrentOnes()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var settings = ((IAgentSettings)runtime).Limits;
        runtime.SetAgentLimits(3, 1);
        var slots = runtime.Host.AgentSlots!;
        Assert.True(slots.Reserve("parent", "first"));
        var token = TestContext.Current.CancellationToken;
        var waiting = slots.EnterAsync("parent", "second", token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(new AgentLimits(3, 2), settings.ChangeConcurrent(settings.Read(), 2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(new AgentLimits(1, 1), settings.ChangeTotal(settings.Read(), 1));
        Assert.Equal(2, slots.Snapshot().Length);
        Assert.Throws<InvalidOperationException>(() => slots.Reserve("parent", "third"));
        slots.Release("first");
        slots.Release("second");
    }
}
