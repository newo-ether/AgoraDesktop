using System.Threading.Channels;

namespace Agora.Execution;

internal sealed class ConversationMailbox
{
    private sealed record Submission(Action Execute, Action<Exception> Fail, bool Internal);
    private readonly Channel<Submission> mailbox = Channel.CreateBounded<Submission>(new BoundedChannelOptions(64)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
    });
    private readonly Task consumer;
    private readonly HashSet<Task> acceptedTasks = new();
    private int closing;
    private int closed;
    private volatile bool graphMaintenance;

    internal ConversationMailbox() => consumer = Task.Run(ConsumeAsync);

    internal bool Closing => Volatile.Read(ref closing) != 0;
    internal bool Maintenance => graphMaintenance;
    internal void SetMaintenance(bool reserved) => graphMaintenance = reserved;
    internal bool HasPending => acceptedTasks.Any(task => !task.IsCompleted);
    internal Task[] CaptureTasks() => acceptedTasks.ToArray();

    internal void BeginClosing() => Interlocked.Exchange(ref closing, 1);

    internal Task CompleteAsync()
    {
        Interlocked.Exchange(ref closed, 1);
        mailbox.Writer.TryComplete();
        return consumer;
    }

    internal Task<T> InvokeOwnedAsync<T>(Func<T> action) => InvokeAsync(action, internalWork: true);

    // Actions are synchronous mailbox-owned mutations, never external I/O or worker callbacks.
    internal async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default, bool internalWork = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0 || (!internalWork && Closing), typeof(ConversationRuntime));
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

    private async Task ConsumeAsync()
    {
        await foreach (var submission in mailbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Closing && !submission.Internal)
                submission.Fail(new ObjectDisposedException(nameof(ConversationRuntime)));
            else submission.Execute();
        }
    }

    internal Task<T> Track<T>(Task<T> task)
    {
        acceptedTasks.Add(task);
        _ = task.ContinueWith(async completed =>
        {
            try { await InvokeOwnedAsync(() => acceptedTasks.Remove(completed)).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        return task;
    }
}
