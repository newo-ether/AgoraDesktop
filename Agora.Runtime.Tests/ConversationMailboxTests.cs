using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationMailboxTests
{
    [Fact]
    public async Task HostReturnsOneSessionPerConversationAndDoesNotDisposeCallerStore()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        var host = new RuntimeHost(store);
        var sessions = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => host.OpenConversation("c"))));
        Assert.All(sessions, session => Assert.Same(sessions[0], session));
        Assert.NotSame(sessions[0], host.OpenConversation("other"));
        await host.DisposeAsync();
        await host.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => host.OpenConversation("c"));
        Assert.Null(store.ReadSnapshot("c"));
    }

    [Fact]
    public async Task CommandsPreserveSubmissionOrderAndProductionReducerResults()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var identity = new RuntimeRunIdentity("c", 1);
        var acquired = await session.DispatchAsync(() => new ConversationCommand.AcquireSlot(identity), TestContext.Current.CancellationToken);
        Assert.Equal(ConversationRuntimeReducer.Reduce(new RunState.Idle("c"), new ConversationCommand.AcquireSlot(identity)), acquired);
        var settled = await session.DispatchAsync(() => new ConversationCommand.CoroutineSettled(identity), TestContext.Current.CancellationToken);
        Assert.IsType<RunEffect.ReleaseSlot>(Assert.Single(settled.Effects));
        Assert.Equal(new RunState.Idle("c"), await session.ReadStateAsync());
    }

    [Fact]
    public async Task CancelledUnprocessedClaimDoesNotAcquireSlot()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = session.InvokeAsync(() => { entered.Set(); release.Wait(); return true; }, TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();
        Task<Transition>? claim = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            claim = session.DispatchAsync(() => new ConversationCommand.SendRequested(Input()), cancel.Token);
            cancel.Cancel();
        }
        finally { release.Set(); }
        await blocker;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claim!);
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task CancellationInsideAcceptedClaimRollsBackExactIdentity()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.DispatchAsync(() =>
        {
            cancel.Cancel();
            return new ConversationCommand.SendRequested(Input());
        }, cancel.Token));
        Assert.IsType<RunState.Idle>(await session.ReadStateAsync());
    }

    [Fact]
    public async Task SaturationWaitsWithoutDroppingAndCancellationDoesNotBlockNextCommand()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = session.InvokeAsync(() => { entered.Set(); release.Wait(); return -1; }, TestContext.Current.CancellationToken);
        var observed = new List<int>();
        Task<int>[] queued = [];
        Task<int>? cancelled = null;
        using var cancel = new CancellationTokenSource();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            queued = Enumerable.Range(0, 64).Select(i => session.InvokeAsync(() => { observed.Add(i); return i; }, TestContext.Current.CancellationToken)).ToArray();
            cancelled = session.InvokeAsync(() => 99, cancel.Token);
            Assert.False(cancelled.IsCompleted);
            cancel.Cancel();
        }
        finally { release.Set(); }
        await blocker;
        Assert.Equal(Enumerable.Range(0, 64), await Task.WhenAll(queued));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled!);
        Assert.Equal(Enumerable.Range(0, 64), observed);
        Assert.Equal(100, await session.InvokeAsync(() => 100, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task HandlerFailureAndStaleResultsDoNotKillConsumerOrChangeOwner()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(() => throw new InvalidOperationException("injected"), TestContext.Current.CancellationToken));
        var accepted = await session.DispatchAsync(() => new ConversationCommand.SendRequested(Input()), TestContext.Current.CancellationToken);
        var stale = await session.DispatchAsync(() => new ConversationCommand.InputPersisted(new RunEffectIdentity("c", 2, "r", 0, "input")), TestContext.Current.CancellationToken);
        Assert.False(stale.Accepted);
        Assert.Equal(accepted.NewState, await session.ReadStateAsync());
        await session.DispatchAsync(() => new ConversationCommand.InputPersisted(Input()), TestContext.Current.CancellationToken);
        var duplicate = await session.DispatchAsync(() => new ConversationCommand.InputPersisted(Input()), TestContext.Current.CancellationToken);
        Assert.False(duplicate.Accepted);
        Assert.Empty(duplicate.Effects);
    }

    [Fact]
    public async Task DisposalRejectsQueuedAndNewSubmissionsButOtherConversationRemainsIndependent()
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = session.InvokeAsync(() => { entered.Set(); release.Wait(); return true; }, TestContext.Current.CancellationToken);
        Task<RunState>? pending = null;
        Task? disposal = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.IsType<RunState.Idle>(await host.OpenConversation("other").ReadStateAsync());
            pending = session.ReadStateAsync();
            disposal = session.DisposeAsync().AsTask();
        }
        finally { release.Set(); }
        await blocker;
        await disposal!;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending!);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadStateAsync());
    }

    private static RunEffectIdentity Input() => new("c", 1, "r", 0, "input");
}
