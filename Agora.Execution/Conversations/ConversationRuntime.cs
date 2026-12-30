using System.Threading.Channels;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConversationRuntime : IAsyncDisposable
{
    private sealed record Submission(Action Execute, Action<Exception> Fail, bool Internal);
    private readonly Channel<Submission> mailbox = Channel.CreateBounded<Submission>(new BoundedChannelOptions(64)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
    });
    private readonly SqliteConversationStore store;
    private readonly Task consumer;
    private RunState state;
    private long ownerToken;
    private readonly object disposalGate = new();
    private Task? disposal;
    private readonly HashSet<Task> acceptedTasks = new();
    private int closing;
    private int closed;
    public string ConversationId { get; }

    internal ConversationRuntime(string conversationId, SqliteConversationStore store)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ConversationId = conversationId;
        this.store = store;
        state = new RunState.Idle(conversationId);
        consumer = Task.Run(ConsumeAsync);
    }

    public Task<RunState> ReadStateAsync() => InvokeAsync(() => state);

    // The mailbox swaps one immutable RunState reference at a time, so a volatile read is
    // safe outside it. Display reads this to decide which conversations belong to a live run.
    public bool HasActiveRun => Volatile.Read(ref state) is not RunState.Idle;
    private Task<T> InvokeOwnedAsync<T>(Func<T> action) => InvokeAsync(action, internalWork: true);

    // Actions are synchronous mailbox-owned mutations, never external I/O or worker callbacks.
    internal async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default, bool internalWork = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0 || (!internalWork && Volatile.Read(ref closing) != 0), this);
        if (!internalWork && graphMaintenance) throw new InvalidOperationException("Conversation import is in progress.");
        var reply = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = new Submission(() =>
        {
            if (cancellationToken.IsCancellationRequested) reply.TrySetCanceled(cancellationToken);
            else if (!internalWork && graphMaintenance) reply.TrySetException(new InvalidOperationException("Conversation import is in progress."));
            else
            {
                try { reply.TrySetResult(action()); }
                catch (Exception error) { reply.TrySetException(error); }
            }
        }, error => reply.TrySetException(error), internalWork);
        try { await mailbox.Writer.WriteAsync(submission, cancellationToken).ConfigureAwait(false); }
        catch (ChannelClosedException) { throw new ObjectDisposedException(nameof(ConversationRuntime)); }
        return await reply.Task.ConfigureAwait(false);
    }

    internal async Task<Transition> DispatchAsync(Func<ConversationCommand> factory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var pending = InvokeAsync(() => Apply(factory()), cancellationToken);
        try
        {
            var result = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A claim reduced before cancellation must be explicitly abandoned by its exact identity.
            try
            {
                var result = await pending.ConfigureAwait(false);
                var claim = result.Effects.OfType<RunEffect.PersistAcceptedInput>().SingleOrDefault();
                if (claim is not null)
                    await InvokeAsync(() => Apply(new ConversationCommand.SendLaunchAbandoned(claim.Identity))).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            throw;
        }
    }

    private Transition Apply(ConversationCommand command)
    {
        var transition = ConversationRuntimeReducer.Reduce(state, command);
        state = transition.NewState;
        return transition;
    }

    private long NextOwnerToken() => ownerToken = checked(ownerToken + 1);

    private async Task ConsumeAsync()
    {
        await foreach (var submission in mailbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Volatile.Read(ref closing) != 0 && !submission.Internal)
                submission.Fail(new ObjectDisposedException(nameof(ConversationRuntime)));
            else submission.Execute();
        }
    }

    private Task<T> Track<T>(Task<T> task)
    {
        acceptedTasks.Add(task);
        _ = task.ContinueWith(async completed =>
        {
            try { await InvokeOwnedAsync(() => acceptedTasks.Remove(completed)).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        return task;
    }

    public ValueTask DisposeAsync()
    {
        lock (disposalGate)
        {
            Interlocked.Exchange(ref closing, 1);
            return new ValueTask(disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var resources = await InvokeOwnedAsync(() =>
        {
            if (ownedRun is not null && state is not RunState.Stopping &&
                state is not RunState.Finalizing { PersistenceFailureReported: true }) RequestOwnedStop(ownedRun);
            return (Tasks: acceptedTasks.ToArray(), Work: ownedRun);
        }).ConfigureAwait(false);
        Exception? failure = null;
        bool unsettled = false;
        try { await Task.WhenAll(resources.Tasks).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try
        {
            unsettled = await InvokeOwnedAsync(() => state is not RunState.Idle &&
                (resources.Work is not null || state is RunState.Recovering)).ConfigureAwait(false);
        }
        catch (Exception error) { failure ??= error; }
        finally
        {
            try
            {
                if (resources.Work is not null)
                {
                    await resources.Work.CallerRegistration.DisposeAsync().ConfigureAwait(false);
                    await resources.Work.CancelWork.ConfigureAwait(false);
                }
            }
            catch (Exception error) { failure ??= error; }
            finally
            {
                resources.Work?.Cancellation.Dispose();
                Interlocked.Exchange(ref closed, 1);
                mailbox.Writer.TryComplete();
                await consumer.ConfigureAwait(false);
            }
        }
        if (unsettled) throw new InvalidOperationException("Runtime closed with unsuccessful durable settlement; explicit reopen recovery is required.", failure);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private volatile bool graphMaintenance;

    internal Task ReserveGraphMaintenanceAsync() => InvokeAsync(() =>
    {
        if (graphMaintenance || state is not RunState.Idle || ownedRun is not null || guidance.Count != 0 || preparingGuidance || afterRun is not null || afterCompact is not null)
            throw new InvalidOperationException("Import requires every conversation to be idle without pending guidance.");
        graphMaintenance = true;
        return true;
    }, internalWork: true);

    // Called only after the root is reserved. Block new submissions and let the
    // ordinary cancellation and persistence path finish before removing any row.
    internal Task<Task?> ReserveChildDeletionAsync(string parent) => InvokeAsync(() =>
    {
        if (Agora.Storage.SqliteConversationStore.AgentParent(store.ReadChatHeader(ConversationId)) != parent)
            throw new InvalidOperationException("The child no longer belongs to this conversation.");
        afterRun = null;
        afterCompact = null;
        var work = ownedRun;
        if (work != null) RequestOwnedStop(work);
        graphMaintenance = true;
        return (Task?)work?.Completion.Task;
    });

    internal Task EndChildDeletionAsync(bool deleted) => InvokeOwnedAsync(() =>
    {
        graphMaintenance = deleted;
        if (deleted)
        {
            guidance.Clear();
            PendingGuidanceError = null;
            OnSettled = null;
            AgentSlots?.Release(ConversationId);
            NotifyQueue();
        }
        else DrainGuidance();
        return true;
    });

    // Called from the mailbox after a branch or agent deletion commits.
    internal void SealDeletedGraph() => graphMaintenance = true;

    internal Task ReleaseGraphMaintenanceAsync() => InvokeAsync(() => { graphMaintenance = false; return true; }, internalWork: true);

    internal ExecutionRun? StartGraphGeneration(PreparedGuidance prepared, CancellationToken token) =>
        StartSend(prepared.Request, prepared.Worker, token);

    public Task<T> MutateIdleGraphAsync<T>(Func<T> mutation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        return InvokeAsync(() =>
        {
            if (state is not RunState.Idle || ownedRun is not null || guidance.Count != 0)
                throw new InvalidOperationException("Graph edits require an idle conversation without pending guidance.");
            return mutation();
        }, token);
    }

    // Check the reducer-owned identity inside the mailbox immediately before the mutation.
    internal bool OwnsToolBatch(RunEffectIdentity owner) =>
        state is RunState.Active { ToolPhase: RunToolPhase.Executing current } && current.BatchIdentity == owner;
}
