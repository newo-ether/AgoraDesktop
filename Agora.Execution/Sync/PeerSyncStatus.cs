using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public sealed partial class PeerSyncService
{
    public string ChatStatus(string conversationId) => Details(conversationId)?.Status ?? "";

    private void NotifyChanged()
    {
        lock (gate) grants.Publish(Status, Enabled, lifePending);
        Changed?.Invoke();
    }

    private void OnHistoryWritten(string id)
    {
        lock (gate)
        {
            if (disposed || profile?.Roster is not { } roster) return;
            string pair = Hex(Hash(roster));
            if (!grants.HistoryWritten(pair, id)) return;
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
            foreach (var item in service.grants.Active.Values)
                if (!item.Paused && (item.Confirmed == 0 || Environment.TickCount64 - item.Confirmed > 300000))
                    versions[item.Root] = item.Version;
            return versions.Keys.ToArray();
        }

        public void RecordExport(string root, Agora.Runtime.Sync.SyncChat? tree, string? reason)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                var item = service.grants.Active.Values.FirstOrDefault(x => x.Root == root);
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
                var item = service.grants.Active.Values.FirstOrDefault(x => x.Root == root);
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
                    service.grants.Active.Values.All(x => x.Paused || x.State == "Synced")
                    ? "Synced" : "Some chats pending";
            }
        }
    }
}
