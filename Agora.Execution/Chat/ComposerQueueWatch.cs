namespace Agora.Execution;

// One selected mailbox. Worker callbacks only signal invalidation. At most one
// mailbox read is queued or outstanding, even when a stream claims many items.
public sealed class ComposerQueueWatch : IDisposable
{
    public sealed record Change(QueuedMessage[]? Items, bool Paused);
    private readonly ConversationRuntime owner;
    private readonly Action<ComposerQueueWatch> schedule;
    private readonly object gate = new();
    private QueuedMessage[] items = [];
    private Exception? previousError;
    private bool scheduled;
    private bool changed;
    private bool disposed;

    public ComposerQueueWatch(DesktopRuntime runtime, string conversationId, Action<ComposerQueueWatch> schedule)
        : this(runtime.Host.OpenConversation(conversationId), schedule) { }

    internal ComposerQueueWatch(ConversationRuntime owner, Action<ComposerQueueWatch> schedule)
    {
        this.owner = owner;
        this.schedule = schedule;
        owner.QueueChanged += Changed;
        Changed();
    }

    public string ConversationId => owner.ConversationId;
    public bool HasItems { get { lock (gate) return items.Length != 0; } }

    private void Changed()
    {
        lock (gate)
        {
            if (disposed) return;
            changed = true;
            if (scheduled) return;
            scheduled = true;
        }
        schedule(this);
    }

    public async Task<Change?> ReadAsync()
    {
        lock (gate)
        {
            if (disposed || !scheduled) return null;
            changed = false;
        }
        try
        {
            var next = await owner.ReadQueueAsync().ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || changed) return null;
                var error = owner.PendingGuidanceError;
                var paused = error != null && !ReferenceEquals(error, previousError);
                previousError = error;
                if (items.SequenceEqual(next)) return paused ? new(null, true) : null;
                items = next;
                return new(next, paused);
            }
        }
        catch (ObjectDisposedException) { return null; }
        finally
        {
            bool again;
            lock (gate) again = scheduled = !disposed && changed;
            if (again) schedule(this);
        }
    }

    public async Task RemoveAsync(string id)
    {
        lock (gate) { if (disposed || !items.Any(item => item.Id == id)) return; }
        try { await owner.RemoveQueuedAsync(id).ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* Conversation removal won the race. */ }
    }

    public Task StopAsync(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        lock (gate) { if (disposed) return Task.CompletedTask; }
        // A newer run can reach the mailbox before this click.
        return owner.StopExpectedAsync(runId);
    }

    public Task RetryAsync()
    {
        lock (gate) { if (disposed || items.Length == 0) return Task.CompletedTask; }
        return owner.RetryGuidanceAsync();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            items = [];
            previousError = null;
        }
        owner.QueueChanged -= Changed;
    }
}
