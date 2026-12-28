using Agora.Storage;

namespace Agora.Execution;

// Bootstrap supplies exactly one host; disposing it never disposes the caller-owned store.
public sealed partial class RuntimeHost : IAsyncDisposable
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

    // Process ownership is the only source of truth for a live run after startup; durable
    // rows left by a killed process are recovered before anything can show them as running.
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
}
