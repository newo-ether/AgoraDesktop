using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public sealed partial class PeerSyncService
{
    private sealed class Grant(string root)
    {
        public string Root { get; } = root;
        public string State = "Some chats pending";
        public long Version;
        public long Confirmed;
        public long? ExportedAt;
        public bool Paused;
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

    // Drawer virtualization must never wait on an in-progress database or file operation.
    private volatile Dictionary<string, PeerChatDetails> visible = new();
    public string ChatStatus(string conversationId) => Details(conversationId)?.Status ?? "";

    private void NotifyChanged()
    {
        lock (gate)
        {
            bool offline = Status is "Waiting for phone" or "Connection failed" or "Connecting";
            visible = chatStates.ToDictionary(x => x.Key, x =>
            {
                var grant = x.Value;
                string status = !Enabled || grant.Paused ? "Paused" :
                    Status == "Update both devices to sync" ? Status :
                    offline && grant.State is not ("Transferring attachments" or "Syncing")
                        ? "Waiting for phone" : grant.State == "Synced" && lifePending.Contains(grant.Root)
                            ? "Some chats pending" : grant.State;
                return new PeerChatDetails(status, grant.Failure, grant.LastSynced, grant.Files, grant.Bytes)
                {
                    DevicePaused = !Enabled && !grant.Paused
                };
            });
        }
        Changed?.Invoke();
    }

    private void RefreshGrants(string pair)
    {
        var active = store.SharedSync(pair);
        var paused = store.ListSyncItems(pair).Where(x => x.Paused).Select(x => x.Root).ToHashSet();
        foreach (string key in chatStates.Keys.Except(active.Keys).ToArray()) chatStates.Remove(key);
        foreach (var (id, root) in active)
        {
            if (!chatStates.TryGetValue(id, out var old) || old.Root != root) chatStates[id] = new Grant(root);
            chatStates[id].Paused = paused.Contains(root);
        }
    }

    private void MarkDirty(string id)
    {
        if (id.Length == 0)
            foreach (var grant in chatStates.Values) grant.Dirty();
        else if (chatStates.TryGetValue(id, out var found)) found.Dirty();
    }

    private void OnHistoryWritten(string id)
    {
        lock (gate)
        {
            if (disposed || profile?.Roster is not { } roster) return;
            string pair = Hex(Hash(roster));
            for (var depth = 0; id.Length != 0 && depth < 16 && !chatStates.ContainsKey(id); depth++)
            {
                if (Agora.Storage.SqliteConversationStore.AgentParent(store.ReadChatHeader(id)) is not { } parent) break;
                id = parent;
            }
            if (id.Length == 0) RefreshGrants(pair);
            else if (store.ActiveSyncRoot(pair, id) is { } root)
            {
                if (!chatStates.TryGetValue(id, out var grant) || grant.Root != root)
                    chatStates[id] = new Grant(root);
            }
            else if (!chatStates.Remove(id)) return;
            MarkDirty(id);
            if (Status == "Synced") Status = "Some chats pending";
        }
        NotifyChanged();
    }

    // Do not let a late receipt mark a newer local edit as delivered.
    private sealed class ExchangeState(PeerSyncService service, CancellationToken token)
    {
        private readonly Dictionary<string, long> versions = new();
        private readonly HashSet<string> rejected = new();

        public string[] Pending()
        {
            foreach (var item in service.chatStates.Values)
                if (!item.Paused && (item.Confirmed == 0 || Environment.TickCount64 - item.Confirmed > 300000))
                    versions[item.Root] = item.Version;
            return versions.Keys.ToArray();
        }

        public void RecordExport(string root, Agora.Runtime.Sync.SyncChat? tree, string? reason)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                var item = service.chatStates.Values.FirstOrDefault(x => x.Root == root);
                if (item == null || versions.TryGetValue(root, out var version) && item.Version != version) return;
                if (reason != null || !rejected.Contains(root)) item.Failure = reason;
                item.Files = tree?.Blobs?.Count;
                item.Bytes = tree?.Blobs?.Sum(blob => blob.Size);
            }
        }

        public void Report(string root, string status)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                var item = service.chatStates.Values.FirstOrDefault(x => x.Root == root);
                if (item == null || versions.TryGetValue(root, out var sentVersion) && item.Version != sentVersion) return;
                var reason = status switch
                {
                    "Peer not sharing" => "sharing",
                    "Peer rejected" => "peer",
                    "Generation active" => "busy",
                    "Missing attachment" => "media",
                    "History limit" => "limit",
                    "Unsupported history" => "unsupported",
                    _ => null
                };
                if (status == "Sync blocked" || reason != null)
                {
                    if (!rejected.Add(root)) return;
                    if (reason != null) item.Failure = reason;
                    status = reason == "busy" ? "Some chats pending" : "Sync blocked";
                    item.Confirmed = 0;
                }
                else if (rejected.Contains(root)) return;
                if (status == "Received")
                {
                    if (item.State is "Transferring attachments" or "Syncing")
                        item.State = item.Confirmed == 0 ? "Some chats pending" : "Synced";
                    else return;
                }
                else if (status == "Synced")
                {
                    if (!versions.ContainsKey(root)) return;
                    item.Confirmed = Environment.TickCount64;
                    item.LastSynced = DateTimeOffset.UtcNow;
                    item.Failure = null;
                    item.State = status;
                }
                else item.State = status;
            }
            service.NotifyChanged();
        }

        public void Finish(bool success)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                service.Status = success && service.lifePending.Count == 0 &&
                    service.chatStates.Values.All(x => x.Paused || x.State == "Synced")
                    ? "Synced" : "Some chats pending";
            }
        }
    }
}
