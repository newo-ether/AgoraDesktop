using Agora.Storage;

namespace Agora.Execution.Sync;

// All mutations occur under the owning service's lock. Public reads use the
// last complete publication, including which authorization the user saw.
internal sealed class PeerGrantCatalog(SqliteConversationStore store, AnswerTransfers? answers)
{
    internal sealed class Grant(string root)
    {
        public string Root { get; } = root;
        public string State = "Some chats pending";
        public long Version;
        public long Confirmed;
        public long? ExportedAt;
        private static long nextRevision;
        public long Revision { get; private set; } = Interlocked.Increment(ref nextRevision);
        public bool Paused
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                Revision = Interlocked.Increment(ref nextRevision);
            }
        }
        public DateTimeOffset? LastSynced;
        public string? Failure;
        public int? Files;
        public long? Bytes;
        public void Dirty()
        {
            Version++;
            State = "Some chats pending";
            Confirmed = 0;
            ExportedAt = null;
            Failure = null;
            Files = null;
            Bytes = null;
        }
    }

    private readonly Dictionary<string, Grant> chatStates = new();
    internal IReadOnlyDictionary<string, Grant> Active => chatStates;
    private long unsharedRevision;

    internal void Clear()
    {
        chatStates.Clear();
        unsharedRevision++;
    }

    private bool RemoveGrant(string id)
    {
        if (!chatStates.Remove(id, out var previous)) return false;
        unsharedRevision++;
        answers?.Revoke(previous.Root);
        return true;
    }

    internal PeerChatChoice CurrentChoice(string id) => chatStates.TryGetValue(id, out var grant)
        ? new(id, grant.Root, !grant.Paused, grant.Revision)
        : new(id, null, false, unsharedRevision);

    // Drawer virtualization must never wait on an in-progress database or file operation.
    private sealed record Snapshot(Dictionary<string, PeerChatDetails> Entries, long Unshared);
    private volatile Snapshot visible = new([], 0);

    internal PeerChatDetails? Details(string id) => visible.Entries.GetValueOrDefault(id);
    internal PeerChatChoice DisplayedChoice(string id)
    {
        var snapshot = visible;
        return snapshot.Entries.GetValueOrDefault(id)?.Choice ?? new(id, null, false, snapshot.Unshared);
    }

    internal void Publish(string serviceStatus, bool enabled, HashSet<string> lifePending)
    {
        bool offline = serviceStatus is "Waiting for phone" or "Connection failed" or "Connecting";
        var items = chatStates.ToDictionary(x => x.Key, x =>
        {
            var grant = x.Value;
            string status = !enabled || grant.Paused ? "Paused" :
                serviceStatus == "Update both devices to sync" ? serviceStatus :
                offline && grant.State is not ("Transferring attachments" or "Syncing")
                    ? "Waiting for phone" : grant.State == "Synced" && lifePending.Contains(grant.Root)
                        ? "Some chats pending" : grant.State;
            return new PeerChatDetails(status, grant.Failure, grant.LastSynced, grant.Files, grant.Bytes)
            {
                DevicePaused = !enabled && !grant.Paused,
                Choice = CurrentChoice(x.Key)
            };
        });
        visible = new(items, unsharedRevision);
    }

    internal void Refresh(string pair)
    {
        var active = store.SharedSync(pair);
        var paused = store.ListSyncItems(pair).Where(x => x.Paused).Select(x => x.Root).ToHashSet();
        foreach (string key in chatStates.Keys.Except(active.Keys).ToArray()) RemoveGrant(key);
        foreach (var (id, root) in active)
        {
            if (!chatStates.TryGetValue(id, out var old) || old.Root != root)
            {
                if (old != null) answers?.Revoke(old.Root);
                chatStates[id] = new Grant(root);
            }
            bool suspended = paused.Contains(root);
            if (suspended && !chatStates[id].Paused) answers?.Revoke(root);
            chatStates[id].Paused = suspended;
        }
    }

    internal void MarkDirty(string id)
    {
        if (id.Length == 0)
            foreach (var grant in chatStates.Values) grant.Dirty();
        else if (chatStates.TryGetValue(id, out var found)) found.Dirty();
    }

    internal bool HistoryWritten(string pair, string id)
    {
        for (var depth = 0; id.Length != 0 && depth < 16 && !chatStates.ContainsKey(id); depth++)
        {
            if (SqliteConversationStore.AgentParent(store.ReadChatHeader(id)) is not { } parent) break;
            id = parent;
        }
        if (id.Length == 0) Refresh(pair);
        else if (store.ActiveSyncRoot(pair, id) is { } root)
        {
            if (!chatStates.TryGetValue(id, out var grant) || grant.Root != root)
            {
                if (grant != null) answers?.Revoke(grant.Root);
                chatStates[id] = new Grant(root);
            }
        }
        else if (!RemoveGrant(id)) return false;
        MarkDirty(id);
        return true;
    }
}
