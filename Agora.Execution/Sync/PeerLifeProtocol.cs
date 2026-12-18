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

internal sealed partial class PeerProtocol
{
    // Phase precedes both history streams. Signed statements bind the pair, root and exact
    // bytes. ACKs only cover durable applies, never messages deferred by pause or active work.
    internal async Task<bool> SendLife(PeerLifeDelivery delivery, IReadOnlyDictionary<string, string> states,
        IEnumerable<string> reopen, Func<string, bool> allowed)
    {
        var requests = delivery.Reopen(reopen).Select(Convert.FromHexString).Cast<object>().ToArray();
        await Send(11, requests);
        var (page, complete) = delivery.Pending(states);
        var sent = new Dictionary<string, (string Root, string Digest)>();
        int total = 0;
        foreach (var key in page)
        {
            if (!allowed(key)) { complete = false; continue; }
            var data = Utf8.GetBytes(states[key]);
            if (data.Length is < 1 or > 1_000_000) { complete = false; continue; }
            if (total + data.Length > 4_000_000) { complete = false; break; }
            total += data.Length;
            var digest = Hash(data);
            var record = identity.Record(8, roster, Convert.FromHexString(key), digest);
            sent.Add(Hex(Hash(Pack(record))), (key, Hex(digest)));
            await Send(12, record, data);
        }
        await Send(12, null, null);
        var ack = ArrayOf(await Next(), 2);
        Expect(ack[0], 13);
        var fields = ArrayOf(identity.Verified(ArrayOf(ack[1], 2)), 4);
        Expect(fields[0], 9);
        Expect(fields[1], roster);
        Expect(fields[2], local);
        foreach (var id in ArrayOf(fields[3]))
        {
            Check(sent.Remove(Hex(Bytes(id)), out var item));
            delivery.Accept(item.Root, item.Digest);
        }
        return complete && sent.Count == 0;
    }

    internal async Task ReceiveLife(Action<string, string> apply, Action<string> reopen)
    {
        var request = ArrayOf(await Next(), 2);
        Expect(request[0], 11);
        var seen = new HashSet<string>();
        foreach (var id in ArrayOf(request[1]))
        {
            var root = Hex(Bytes(id));
            PeerInventory.Accept(seen, root);
            reopen(root);
        }
        seen.Clear();
        var accepted = new List<object>();
        int total = 0;
        while (true)
        {
            var packet = ArrayOf(await Next(), 3);
            Expect(packet[0], 12);
            if (packet[1] == null) { Check(packet[2] == null); break; }
            var record = ArrayOf(packet[1], 2);
            var fields = ArrayOf(identity.Verified(record), 4);
            var root = Bytes(fields[2]);
            var bytes = Bytes(packet[2], -1);
            Check(bytes.Length is > 0 and <= 1_000_000 && (total += bytes.Length) <= 4_000_000);
            Expect(fields, new object[] { 8, roster, root, Hash(bytes) });
            PeerInventory.Accept(seen, Hex(root));
            try { apply(Hex(root), Utf8.GetString(bytes)); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or ArgumentException
                or System.Text.Json.JsonException) { continue; }
            accepted.Add(Hash(Pack(record)));
        }
        await Send(13, identity.Record(9, roster, remote, accepted.ToArray()));
    }
}
