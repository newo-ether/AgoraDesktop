using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Each finalized generation and its ordered messages are one immutable change.
// The native graph and portable identity tables are the durable journal. Rebuild
// the frontier from them after a restart instead of trusting a transfer cursor.
internal sealed class RunJournal
{
    internal readonly record struct Need(string Hash, long Length);
    internal readonly Dictionary<string, byte[]> Records = new(StringComparer.Ordinal);
    private readonly List<Need> order = [];
    private readonly List<SyncBlob> files = [];
    internal HashSet<string> Available { get; } = new(StringComparer.Ordinal);
    private SyncMember[] members = [];
    private Dictionary<string, string> snapshots = new(StringComparer.Ordinal);
    private readonly string root;
    private readonly string title;
    private RunJournal(string root, string title) => (this.root, this.title) = (root, title);

    public static RunJournal Capture(SyncChat chat)
    {
        Check(chat.Full);
        var journal = new RunJournal(chat.Root, chat.Title)
        {
            members = (chat.Members ?? []).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            snapshots = chat.Snapshots?.ToDictionary() ?? []
        };
        var graph = Decode(TextPayload.Serialize(chat with { Blobs = [] }), true);
        var messages = ArrayOf(graph[4]).Select(x => ArrayOf(x, 10)).ToLookup(x => Hex(Bytes(x[2])));
        int count = 0;
        foreach (var run in ArrayOf(graph[3]))
        {
            var rows = messages[Hex(Bytes(ArrayOf(run, 5)[0]))].ToArray();
            count += rows.Length;
            var payload = Pack(new object?[] { run, rows }, true);
            var digest = Hex(Hash(payload));
            Check(journal.Records.TryAdd(digest, payload));
            journal.order.Add(new(digest, payload.Length));
        }
        Check(count == chat.Messages.Count);
        foreach (var file in (chat.Blobs ?? []).OrderBy(b => b.Hash, StringComparer.Ordinal))
        {
            if (file.Path.Length > 0) journal.Available.Add(file.Hash);
            journal.files.Add(file);
        }
        journal.Validate();
        return journal;
    }

    private void Validate()
    {
        Check(order.Count is > 0 and <= 4096 && order.All(n => n.Length is > 0 and <= TreeLimit) &&
            order.Sum(n => n.Length) <= TreeLimit && order.DistinctBy(n => n.Hash).Count() == order.Count);
        Check(files.Count <= 1024 && files.All(b => b.Size is >= -1 and <= 134217728 &&
                (b.Size >= 0 || !Available.Contains(b.Hash))) &&
            files.Sum(b => Math.Max(0, b.Size)) <= 536870912 && files.DistinctBy(b => b.Hash).Count() == files.Count);
    }

    public byte[] Manifest() => Pack(new object[] { 4, Convert.FromHexString(root), title,
        order.Select(n => new object[] { Convert.FromHexString(n.Hash), n.Length }).ToArray(),
        files.Select(b => new object[] { Convert.FromHexString(b.Hash), b.Size + 1, Available.Contains(b.Hash) }).ToArray(),
        members.Select(m => new object?[] { Convert.FromHexString(m.Id),
            m.Parent == null ? null : Convert.FromHexString(m.Parent), m.Title,
            m.Runs.Order(StringComparer.Ordinal).Select(Convert.FromHexString).ToArray(), Utf8.GetBytes(m.Plan) }).ToArray(),
        snapshots.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
            new object[] { Convert.FromHexString(s.Key), Utf8.GetBytes(s.Value) }).ToArray()
    }, true);

    public static RunJournal Open(byte[] manifest, byte[] root, SyncChat? local)
    {
        var header = ArrayOf(Decode(manifest, true), 7);
        Expect(header[0], 4);
        Expect(header[1], root);
        var journal = new RunJournal(Hex(root), Str(header[2]));
        foreach (var item in ArrayOf(header[3]))
        {
            var entry = ArrayOf(item, 2);
            journal.order.Add(new(Hex(Bytes(entry[0])), Number(entry[1])));
        }
        foreach (var item in ArrayOf(header[4]))
        {
            var entry = ArrayOf(item, 3);
            var digest = Hex(Bytes(entry[0]));
            Check(entry[2] is bool);
            if ((bool)entry[2]!) journal.Available.Add(digest);
            journal.files.Add(new(digest, Number(entry[1]) - 1, ""));
        }
        Check(ArrayOf(header[5]).Length <= 256);
        journal.members = ArrayOf(header[5]).Select(item =>
        {
            var m = ArrayOf(item, 5);
            return new SyncMember(Hex(Bytes(m[0])), m[1] == null ? null : Hex(Bytes(m[1])), Str(m[2]),
                ArrayOf(m[3]).Select(id => Hex(Bytes(id))).ToArray(), Utf8.GetString(Bytes(m[4], -1)));
        }).ToArray();
        foreach (var item in ArrayOf(header[6]))
        {
            var s = ArrayOf(item, 2);
            Check(journal.snapshots.TryAdd(Hex(Bytes(s[0])), Utf8.GetString(Bytes(s[1], -1))));
        }
        journal.Validate();
        if (local is { Full: true } && local.Root == journal.root)
        {
            var known = Capture(local).Records;
            foreach (var n in journal.order)
                if (known.TryGetValue(n.Hash, out var record) && record.Length == n.Length)
                    journal.Records.Add(n.Hash, record);
        }
        return journal;
    }

    public Need[] Missing() => order.Where(n => !Records.ContainsKey(n.Hash)).ToArray();

    public void Receive(Need need, byte[] data)
    {
        Check(data.Length == need.Length && need.Hash == Hex(Hash(data)));
        Check(Records.TryAdd(need.Hash, data) || Same(Records[need.Hash], data));
    }

    public SyncChat Materialize()
    {
        var runs = new List<object?>();
        var messages = new List<object?[]>();
        string? previous = null;
        foreach (var need in order)
        {
            if (!Records.TryGetValue(need.Hash, out var data)) throw Bad();
            var entry = ArrayOf(Decode(data, true), 2);
            var id = Hex(Bytes(ArrayOf(entry[0], 5)[0]));
            Check(string.CompareOrdinal(previous, id) < 0);
            previous = id;
            runs.Add(entry[0]);
            foreach (var row in ArrayOf(entry[1]))
            {
                var message = ArrayOf(row, 10);
                Check(id == Hex(Bytes(message[2])) && messages.Count < 8192);
                messages.Add(message);
            }
        }
        var key = Convert.FromHexString(root);
        var body = Pack(new object[] { 2, key, title, runs.ToArray(),
            messages.OrderBy(m => Hex(Bytes(m[0])), StringComparer.Ordinal).ToArray(), Array.Empty<object>() }, true);
        return TextPayload.Parse(body, key, true) with { Blobs = files.ToArray(),
            Members = members.Length == 0 ? null : members, Snapshots = snapshots.Count == 0 ? null : snapshots };
    }
}
