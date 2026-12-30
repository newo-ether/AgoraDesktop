using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Receipts are only an optimization. Replays after restart merge the same durable state.
internal sealed class PeerLifeDelivery
{
    private readonly PeerInventory pages = new();
    private readonly PeerInventory requests = new();
    private readonly Dictionary<string, string> delivered = new();
    private long refreshed;

    public string[] Reopen(IEnumerable<string> roots) => requests.Page(roots).ToArray();

    public (IEnumerable<string> Page, bool Complete) Pending(IReadOnlyDictionary<string, string> states)
    {
        lock (delivered)
        {
            long now = Environment.TickCount64;
            if (now - refreshed >= 300000) { delivered.Clear(); refreshed = now; }
            foreach (var key in delivered.Keys.Where(k => !states.ContainsKey(k)).ToArray()) delivered.Remove(key);
            var pending = states.Where(x => !Confirmed(x.Key, x.Value)).Select(x => x.Key).ToArray();
            return (pages.Page(pending), pending.Length <= PeerInventory.PageSize);
        }
    }

    public bool Confirmed(string root, string json)
    {
        lock (delivered) return delivered.GetValueOrDefault(root) == Hex(Hash(Utf8.GetBytes(json)));
    }

    public void Accept(string root, string digest) { lock (delivered) delivered[root] = digest; }
    public void Invalidate(string root) { lock (delivered) delivered.Remove(root); }
}
