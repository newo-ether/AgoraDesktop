using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AccountActionsTests
{
    [Fact]
    public async Task CancelWaitsForUnwindEvenIfAnotherCommandReplacesTheCancelledEntry()
    {
        var actions = new AccountActions();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken first = default;
        var original = actions.Start("a", token =>
        {
            first = token;
            return release.Task;
        });
        actions.Cancel("a");
        Assert.True(first.IsCancellationRequested);
        var calls = new List<string>();
        Task Run(string name)
        {
            calls.Add(name);
            return Task.CompletedTask;
        }
        var superseded = actions.Start("a", _ => Run("old"));
        var replacement = actions.Start("a", _ => Run("new"));
        await actions.Start("b", _ => Run("other"));
        Assert.Equal(["other"], calls);
        release.SetResult();
        await Task.WhenAll(original, superseded, replacement).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["other", "new"], calls);
        await actions.CloseAsync();
    }

    [Fact]
    public async Task ReentrySeesTheRegisteredOwnerAndShutdownDrainsItsWholeChain()
    {
        var actions = new AccountActions();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool unexpected = false;
        Task Late(CancellationToken _)
        {
            unexpected = true;
            return Task.CompletedTask;
        }
        CancellationToken first = default;
        var original = actions.Start("a", token =>
        {
            first = token;
            _ = actions.Start("a", Late);
            return release.Task;
        });
        Assert.True(first.IsCancellationRequested);
        var closing = actions.CloseAsync();
        var again = actions.CloseAsync();
        await actions.Start("b", Late);
        Assert.False(closing.IsCompleted);
        Assert.False(again.IsCompleted);
        release.SetResult();
        await Task.WhenAll(original, closing, again).WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(unexpected);
    }

    [Fact]
    public async Task ImmediateCompletionAndCallbackFailureDoNotPoisonNextAction()
    {
        var actions = new AccountActions();
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = actions.Start("a", token =>
        {
            token.Register(() =>
            {
                callback.SetResult();
                throw new InvalidOperationException();
            });
            return callback.Task;
        });
        bool called = false;
        await actions.Start("a", _ =>
        {
            called = true;
            return Task.CompletedTask;
        }).WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(called);
        await initial;
        await actions.CloseAsync();
    }

    [Fact]
    public async Task DisposeIsSharedBetweenCallersAndLateAccountRequestsDoNothing()
    {
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var first = runtime.DisposeAsync().AsTask();
        Assert.Same(first, runtime.DisposeAsync().AsTask());
        await first;
        runtime.StartAccountSignIn(DeepSeekAccount.ProviderDisplayName);
        runtime.StartAccountSignOut(DeepSeekAccount.ProviderDisplayName);
        await runtime.DisposeAsync();
    }
}
