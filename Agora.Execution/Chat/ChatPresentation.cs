using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// Preserve creation order for agent panels and recency order for the ordinary drawer.
// Both are projections of the same catalog, published together with the activity set.
public sealed class ChatCatalog
{
    public static ChatCatalog Empty { get; } = new([], new HashSet<string>());
    public IReadOnlyList<StoredConversation> Chats { get; }
    public IReadOnlyList<StoredConversation> Agents { get; }
    public IReadOnlySet<string> Generating { get; }
    private readonly Dictionary<string, StoredConversation> byId;
    private readonly HashSet<string> activeFamilies;

    internal ChatCatalog(IReadOnlyList<StoredConversation> catalog, IReadOnlySet<string> generating)
    {
        var ordinary = new List<StoredConversation>();
        var agents = new List<StoredConversation>();
        activeFamilies = new(generating, StringComparer.Ordinal);
        byId = new(StringComparer.Ordinal);
        foreach (var chat in catalog)
        {
            if (SqliteConversationStore.AgentParent(chat) is { } parent)
            {
                agents.Add(chat);
                if (generating.Contains(chat.Id)) activeFamilies.Add(parent);
            }
            else { ordinary.Add(chat); byId.Add(chat.Id, chat); }
        }
        Chats = ordinary.OrderByDescending(c => c.LastUpdated).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
        Agents = agents;
        Generating = generating;
    }

    public StoredConversation? Find(string? id) => id == null ? null : byId.GetValueOrDefault(id);
    public bool FamilyActive(string id) => activeFamilies.Contains(id);
}

public sealed record ChatFrame(ChatPath? Path, ChatCatalog? Catalog, BranchReplacement.Target? Target)
{
    public DurableGraphSnapshot? Graph => Path?.Graph;
}
public sealed record ChatReply(string ConversationId, bool First, RunStatus Status, bool Automation, bool InCall);

internal interface IChatPresentationSource
{
    event Action<string>? AgentActivityChanged;
    Task<DurableGraphSnapshot?> OpenAsync(string conversationId, CancellationToken token = default);
    IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false, int? limit = null);
    IReadOnlySet<string> ReadGeneratingConversations();
    string? TaskSource(StoredConversation chat);
    bool IsVoiceCall(string conversationId);
}

internal interface IChatSignals
{
    ComposerQueueWatch WatchQueue(string conversationId, Action<ComposerQueueWatch> schedule);
    event Action<StreamingCheckpointUpdate>? StreamingCheckpoint;
    event Action<string, bool, RunStatus, bool>? ReplyFinished;
}

// One subscription per window. Worker notifications never take the dispatcher lock,
// wait on SQL, or invoke observers under the gate. A branch can temporarily defer
// reads without losing notifications that arrive after its snapshot starts.
public sealed class ChatPresentation : IDisposable
{
    private readonly IChatPresentationStore store;
    private readonly IChatPresentationSource source;
    private readonly IChatSignals signals;
    private readonly Action scheduleRead;
    private readonly Action schedulePatch;
    private readonly Action<ChatReply> reply;
    private readonly object gate = new();
    private readonly HashSet<string> dirty = new(StringComparer.Ordinal);
    private bool reading;
    private int foregroundReads;
    private bool disposed;
    private string? selected;
    private CancellationTokenSource? acknowledgement;
    private StreamingCheckpointUpdate? pending;

    public ChatPresentation(DesktopRuntime runtime, Action scheduleRead, Action schedulePatch, Action<ChatReply> reply)
    {
        store = runtime.Store;
        source = runtime;
        signals = runtime.Host;
        this.scheduleRead = scheduleRead;
        this.schedulePatch = schedulePatch;
        this.reply = reply;
        store.Changed += Invalidate;
        source.AgentActivityChanged += Invalidate;
        signals.StreamingCheckpoint += Checkpoint;
        signals.ReplyFinished += Finished;
    }

    public ComposerQueueWatch WatchQueue(string conversationId, Action<ComposerQueueWatch> schedule)
    {
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        return signals.WatchQueue(conversationId, schedule);
    }

    public void Select(string id)
    {
        lock (gate)
        {
            if (disposed) return;
            RevokeRead();
            selected = id;
            pending = null;
        }
    }

    public void Invalidate(string id)
    {
        lock (gate)
        {
            if (disposed || !dirty.Add(id) || reading || foregroundReads != 0) return;
            reading = true;
        }
        scheduleRead();
    }

    public bool TakeChanges(string current, out bool onlyCurrent)
    {
        lock (gate)
        {
            onlyCurrent = dirty.Count == 1 && dirty.Contains(current);
            if (disposed || foregroundReads != 0 || dirty.Count == 0) return false;
            dirty.Clear();
            return true;
        }
    }

    // Reschedule atomically with releasing the current reader. An event received
    // during the read always gets a subsequent pass, even after a failed read.
    public void EndRead(bool deferred)
    {
        lock (gate)
        {
            reading = false;
            if (disposed || deferred || foregroundReads != 0 || dirty.Count == 0) return;
            reading = true;
        }
        scheduleRead();
    }

    public void Resume()
    {
        lock (gate)
        {
            if (disposed || reading || foregroundReads != 0 || dirty.Count == 0) return;
            reading = true;
        }
        scheduleRead();
    }

    // Keep recovery, first layout and read acknowledgement in one publication.
    // Streaming deltas may continue patching, but a background read cannot preempt it.
    public IDisposable HoldRefresh()
    {
        lock (gate) foregroundReads++;
        return new Hold(this);
    }

    private sealed class Hold(ChatPresentation owner) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            lock (owner.gate) owner.foregroundReads--;
            owner.Resume();
        }
    }

    internal void Checkpoint(StreamingCheckpointUpdate update)
    {
        lock (gate)
        {
            if (disposed || selected != update.ConversationId) return;
            var previous = pending;
            pending = update;
            if (previous != null) return;
        }
        schedulePatch();
    }

    public StreamingCheckpointUpdate? TakePatch()
    {
        lock (gate)
        {
            var patch = pending;
            pending = null;
            return patch;
        }
    }

    private void Finished(string id, bool first, RunStatus status, bool automation)
    {
        lock (gate) { if (disposed) return; }
        reply(new(id, first, status, automation, source.IsVoiceCall(id)));
    }

    public async Task<ChatFrame> ReadAsync(string id, bool recover = false, bool liveOnly = false,
        BranchReplacement? replacement = null)
    {
        // An explicit full reload covers changes already announced. Never consume
        // another invalidation in the background after the display read was taken.
        if (!liveOnly) lock (gate) dirty.Clear();
        return await Task.Run(async () =>
        {
            var graph = recover ? await source.OpenAsync(id).ConfigureAwait(false) : store.ReadSnapshot(id);
            var path = graph == null ? null : new ChatPath(graph);
            if (liveOnly && !recover && replacement == null && graph?.Runs.Any(run => run.IsLive) == true)
                return new ChatFrame(path, null, null);
            var catalog = new ChatCatalog(source.ReadChatCatalog(creationOrder: true), source.ReadGeneratingConversations());
            return new ChatFrame(path, catalog, replacement?.Resolve(graph));
        }).ConfigureAwait(false);
    }

    public IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token) =>
        store.ReadFootprints(out mediaBytes, token);

    public async Task<BranchRemovalConfirmation> ConfirmRemovalAsync(DurableGraphSnapshot displayed, bool shared)
    {
        if (!shared) return new(displayed, null, null);
        var pair = store.NewChatSync.Pair ?? throw new SyncScopeChangedException();
        var root = await Task.Run(() => store.ActiveSyncRoot(pair, displayed.Conversation.Id)).ConfigureAwait(false);
        return new(displayed, pair, root ?? throw new SyncScopeChangedException());
    }

    public Task<StoredConversation?> FindParentAsync(string id) => Task.Run(() => store.ReadChatHeader(id));

    public Task<bool?> ClassifyReplyAsync(ChatReply response) => Task.Run<bool?>(() =>
    {
        var chat = store.ReadChatHeader(response.ConversationId);
        return chat == null || SqliteConversationStore.AgentParent(chat) != null
            ? null : response.Automation || source.TaskSource(chat) != null;
    });

    public Task MarkReadAsync(StoredConversation presented)
    {
        CancellationToken token;
        lock (gate)
        {
            if (disposed || selected != presented.Id) return Task.CompletedTask;
            token = (acknowledgement ??= new()).Token;
        }
        return Task.Run(() => store.MarkGenerationRead(presented, token));
    }

    // Private, polling-only token. No callbacks or SQL run under the presentation lock.
    private void RevokeRead()
    {
        acknowledgement?.Cancel();
        acknowledgement?.Dispose();
        acknowledgement = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            RevokeRead();
            dirty.Clear();
            pending = null;
        }
        store.Changed -= Invalidate;
        source.AgentActivityChanged -= Invalidate;
        signals.StreamingCheckpoint -= Checkpoint;
        signals.ReplyFinished -= Finished;
    }
}
