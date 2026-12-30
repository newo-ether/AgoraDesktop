using Agora.Storage;
using Agora.Runtime;

namespace Agora.Execution;

// Bootstrap supplies exactly one host; disposing it never disposes the caller-owned store.
public sealed class RuntimeHost : IAsyncDisposable, IChatSignals
{
    private readonly object gate = new();
    private readonly Dictionary<string, ConversationRuntime> sessions = new(StringComparer.Ordinal);
    private readonly SqliteConversationStore store;
    private Task? disposal;
    internal AgentCapacity? AgentSlots { get; set; }
    // In-flight snapshots for display; each session publishes under its own id.
    public event Action<StreamingCheckpointUpdate>? StreamingCheckpoint;
    public event Action<string, bool, Agora.Runtime.RunStatus, bool>? ReplyFinished;

    private void OnSessionStreaming(StreamingCheckpointUpdate update) => StreamingCheckpoint?.Invoke(update);

    public RuntimeHost(SqliteConversationStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
    }

    // Dormant rows are recovered on explicit open. Only process owners count here.
    public IReadOnlySet<string> ReadActiveConversations()
    {
        lock (gate)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, session) in sessions)
                if (session.HasActiveRun) result.Add(id);
            return result;
        }
    }

    internal Task<QueuedMessage[]> ReadManualQueueAsync(string id)
    {
        lock (gate)
            return sessions.TryGetValue(id, out var session) ? session.ReadManualQueueAsync() : Task.FromResult<QueuedMessage[]>([]);
    }

    ComposerQueueWatch IChatSignals.WatchQueue(string conversationId, Action<ComposerQueueWatch> schedule) =>
        new(OpenConversation(conversationId), schedule);

    public ConversationRuntime OpenConversation(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (graphMaintenance) throw new InvalidOperationException("Conversation import is in progress.");
            if (!sessions.TryGetValue(conversationId, out var session))
            {
                sessions.Add(conversationId, session = new ConversationRuntime(conversationId, store) { AgentSlots = AgentSlots });
                session.StreamingCheckpointPublished += OnSessionStreaming;
                session.ReplyFinished += (id, first, status, automation) => ReplyFinished?.Invoke(id, first, status, automation);
            }
            return session;
        }
    }

    // All affected mailboxes remain reserved until disposal starts. A stale
    // holder cannot admit a send into an ID reused by a subsequent import.
    internal async Task RetireDeletedAsync(IEnumerable<ConversationRuntime> removed)
    {
        var retiring = removed.ToArray();
        Task[] draining;
        lock (gate)
        {
            draining = retiring.Select(session => session.DisposeAsync().AsTask()).ToArray();
        }
        try { await Task.WhenAll(draining).ConfigureAwait(false); }
        finally
        {
            lock (gate)
                foreach (var session in retiring)
                    if (sessions.GetValueOrDefault(session.ConversationId) == session)
                    {
                        session.StreamingCheckpointPublished -= OnSessionStreaming;
                        sessions.Remove(session.ConversationId);
                    }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
            return new ValueTask(disposal ??= CloseAfterArchiveAsync(sessions.Values.ToArray(), archiveFinished?.Task));
    }

    private static async Task CloseAfterArchiveAsync(ConversationRuntime[] current, Task? archive)
    {
        if (archive is not null) await archive.ConfigureAwait(false);
        await Task.WhenAll(current.Select(session => session.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
    internal async Task RecoverOpenedFamilyAsync(string selected, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selected);
        token.ThrowIfCancellationRequested();
        await ValidateAsync(selected, selected, null, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var (root, children) = store.Recovery.ReadFamily(selected);
        if (root == null || selected != root && !children.Contains(selected)) return;
        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            if (child == selected || child == root) continue;
            try { await ValidateAsync(selected, child, root, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (ObjectDisposedException) { throw; }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Sibling recovery failed: {0}", error.GetType().Name);
            }
        }
    }

    private Task<bool> ValidateAsync(string selected, string id, string? root, CancellationToken token)
    {
        ConversationRuntime? session;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal != null, this);
            if (graphMaintenance) throw new InvalidOperationException("Conversation import is in progress.");
            session = sessions.GetValueOrDefault(id);
        }

        // Check the session and delegation again after taking the SQLite write reservation.
        // A later admission must wait for that transaction. No mailbox waits under the store lock.
        bool Admit(RunRecoverySnapshot? live)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (disposal != null || graphMaintenance || sessions.GetValueOrDefault(id) != session) return false;
            }
            if (AgentSlots?.Snapshot().Contains(id) == true) return false;
            if (live == null) return true;
            var transition = ConversationRuntimeReducer.Reduce(new RunState.Idle(id), new ConversationCommand.Recover(live));
            return transition.Effects is [RunEffect.RecoverDurableRun];
        }

        bool Repair() => store.Recovery.Validate(selected, id, root,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Admit);

        // Existing owners serialize the idle check and transaction with admission.
        // Untouched children do not acquire long-lived mailbox consumers.
        return session == null ? Task.Run(Repair, token)
            : session.InvokeAsync(() => session.CanAdmitAutomation && Repair(), token);
    }

    private bool graphMaintenance;
    private TaskCompletionSource? archiveFinished;

    internal async Task<T> MutateArchiveAsync<T>(Func<T> mutation, CancellationToken token)
    {
        ConversationRuntime[] current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (graphMaintenance) throw new InvalidOperationException("Another conversation import is in progress.");
            graphMaintenance = true;
            archiveFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = sessions.Values.ToArray();
        }
        var reserved = new List<ConversationRuntime>();
        try
        {
            foreach (var session in current)
            {
                token.ThrowIfCancellationRequested();
                await session.ReserveGraphMaintenanceAsync().ConfigureAwait(false);
                reserved.Add(session);
            }
            token.ThrowIfCancellationRequested();
            return mutation();
        }
        finally
        {
            try
            {
                foreach (var session in reserved) await session.ReleaseGraphMaintenanceAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (gate) { graphMaintenance = false; archiveFinished!.TrySetResult(); archiveFinished = null; }
            }
        }
    }
}
