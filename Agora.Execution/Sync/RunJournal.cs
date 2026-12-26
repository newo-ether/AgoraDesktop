using System.Security.Cryptography;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Each finalized generation and its ordered messages are one immutable change.
// The native graph and portable identity tables are the durable journal. Rebuild
// the frontier from them after a restart instead of trusting a transfer cursor.
internal sealed class RunJournal
{
    internal readonly record struct Need(string Hash, long Length);
    internal const long JournalLimit = 164L * 1024 * 1024;
    // A retained revision is valid only for the exact immutable row instances
    // and an equal Run header. The key is weak so eviction releases the journal too.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyncMessage, Revision> Revisions = new();

    private static Revision GetRevision(SyncRun run, SyncMessage[] rows)
    {
        Check(rows.Length > 0);
        if (Revisions.TryGetValue(rows[0], out var previous) && previous.Run == run &&
            previous.Rows.Length == rows.Length)
        {
            int i = 0;
            while (i < rows.Length && ReferenceEquals(rows[i], previous.Rows[i])) i++;
            if (i == rows.Length) return previous;
        }
        var revision = new Revision(run, rows);
        Revisions.AddOrUpdate(rows[0], revision);
        return revision;
    }

    private sealed class Revision(SyncRun run, SyncMessage[] rows)
    {
        public SyncRun Run => run;
        public SyncMessage[] Rows => rows;
        private string? stamp;
        public string Stamp => stamp ??= Hex(Hash(Data(true)));

        public byte[] Data(bool compact = false)
        {
            static byte[] StampField(string value)
            {
                if (value.Length < 2048) return Hash(Utf8.GetBytes(value));
                // Same strict UTF-8 digest as the wire encoder, without a large temporary
                // byte array for every already acknowledged text and trace field.
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var encoder = Utf8.GetEncoder();
                Span<byte> buffer = stackalloc byte[8192];
                var remaining = value.AsSpan();
                while (!remaining.IsEmpty)
                {
                    encoder.Convert(remaining, buffer, true, out var used, out var written, out _);
                    hash.AppendData(buffer[..written]);
                    remaining = remaining[used..];
                }
                return hash.GetHashAndReset();
            }
            byte[] Field(string value) => compact ? StampField(value) : Utf8.GetBytes(value);
            static byte[]? Parent(string? value) => value == null ? null : TextPayload.Id(value);
            object?[] header = [TextPayload.Id(run.Id), Parent(run.ParentId), run.Status, run.StartedAt, run.EndedAt];
            return Pack(new object[] { header, rows.Select(m => new object?[] {
                TextPayload.Id(m.Id), Parent(m.ParentId), TextPayload.Id(m.RunId), m.Sequence,
                m.Role, m.Status, m.Timestamp, Field(m.Text), m.Model, m.Detail == null ? null : Field(m.Detail)
            }).ToArray() }, true);
        }
    }

    private readonly Dictionary<string, Revision> records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Need> index = new(StringComparer.Ordinal);
    private int receivedRows;
    internal int EncodedCount { get; private set; }
    internal void Confirm(RunCheckpoint checkpoint, byte[] edit)
    {
        Check(index.Count == order.Count);
        checkpoint.Confirm(edit, index);
    }
    internal byte[] Record(string key) => records[key].Data();
    internal byte[] Take(string key) => records.Remove(key, out var value) ? value.Data() : throw Bad();
    private readonly List<Need> order = [];
    private readonly List<SyncBlob> files = [];
    internal HashSet<string> Available { get; } = new(StringComparer.Ordinal);
    private SyncMember[] members = [];
    private Dictionary<string, string> snapshots = new(StringComparer.Ordinal);
    private readonly string root;
    private readonly string title;
    private RunJournal(string root, string title) => (this.root, this.title) = (root, title);

    public static RunJournal Capture(SyncChat chat, RunCheckpoint? checkpoint = null)
    {
        Check(chat.Full && chat.Runs.Count is > 0 and <= 4096 && chat.Messages.Count is > 0 and <= 8192);
        var journal = new RunJournal(chat.Root, chat.Title)
        {
            members = (chat.Members ?? []).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            snapshots = chat.Snapshots?.ToDictionary() ?? []
        };
        var known = checkpoint?.Load() ?? [];
        var messages = chat.Messages.OrderBy(m => m.Id, StringComparer.Ordinal)
            .GroupBy(m => m.RunId).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var run in chat.Runs.OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            if (!messages.Remove(run.Id, out var rows)) throw Bad();
            Check(rows.Sum(m => (long)m.Text.Length + (m.Detail?.Length ?? 0) + (m.Model?.Length ?? 0)) <= TreeLimit);
            var revision = GetRevision(run, rows);
            if (!known.TryGetValue(revision.Stamp, out var need))
            {
                var payload = revision.Data();
                need = new(Hex(Hash(payload)), payload.Length);
                journal.EncodedCount++;
            }
            Check(journal.records.TryAdd(need.Hash, revision));
            journal.index.Add(revision.Stamp, need);
            journal.order.Add(need);
        }
        Check(messages.Count == 0);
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
            order.Sum(n => n.Length) <= JournalLimit && order.DistinctBy(n => n.Hash).Count() == order.Count);
        Check(files.Count <= 1024 && files.All(b => b.Size is >= -1 and <= 134217728 &&
                (b.Size >= 0 || !Available.Contains(b.Hash))) &&
            files.Sum(b => Math.Max(0, b.Size)) <= 536870912 && files.DistinctBy(b => b.Hash).Count() == files.Count);
    }

    public byte[] Manifest() => Pack(new object[] { 5, Convert.FromHexString(root), title,
        order.Select(n => new object[] { Convert.FromHexString(n.Hash), n.Length }).ToArray(),
        files.Select(b => new object[] { Convert.FromHexString(b.Hash), b.Size + 1, Available.Contains(b.Hash) }).ToArray(),
        members.Select(m => new object?[] { Convert.FromHexString(m.Id),
            m.Parent == null ? null : Convert.FromHexString(m.Parent), m.Title,
            m.Runs.Order(StringComparer.Ordinal).Select(Convert.FromHexString).ToArray(), Utf8.GetBytes(m.Plan) }).ToArray(),
        snapshots.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
            new object[] { Convert.FromHexString(s.Key), Utf8.GetBytes(s.Value) }).ToArray()
    }, true);

    internal bool ConfirmedLocal { get; private set; }

    public static RunJournal Open(byte[] manifest, byte[] root, SyncChat? local,
        RunCheckpoint? checkpoint = null, byte[]? edit = null)
    {
        var header = ArrayOf(Decode(manifest, true), 7);
        Expect(header[0], 5);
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
            var known = Capture(local, checkpoint);
            // Require an exact fresh projection, including plan state and actual media availability.
            journal.ConfirmedLocal = edit != null && checkpoint?.Matches(edit) == true &&
                (local.Blobs ?? []).All(b => b.Path.Length > 0) && Same(known.Manifest(), manifest);
            foreach (var n in journal.order)
            {
                if (!known.records.TryGetValue(n.Hash, out var revision)) continue;
                Check(known.index[revision.Stamp] == n);
                journal.receivedRows += revision.Rows.Length;
                journal.records.Add(n.Hash, revision);
                journal.index.Add(revision.Stamp, n);
            }
        }
        return journal;
    }

    internal IEnumerable<List<Need>> Pages()
    {
        var page = new List<Need>();
        long total = 0;
        foreach (var need in Missing())
        {
            if (page.Count == PeerInventory.PageSize || (page.Count > 0 && total + need.Length > 4 * 1024 * 1024))
            {
                yield return page;
                page = [];
                total = 0;
            }
            total += need.Length;
            page.Add(need);
        }
        if (page.Count > 0) yield return page;
    }

    public Need[] Missing() => order.Where(n => !records.ContainsKey(n.Hash)).ToArray();

    public void Receive(Need need, byte[] data)
    {
        Check(data.Length == need.Length && need.Hash == Hex(Hash(data)) && order.Contains(need));
        if (records.ContainsKey(need.Hash)) return;
        var entry = ArrayOf(Decode(data, true), 2);
        var run = TextPayload.ParseRun(entry[0]);
        var raw = ArrayOf(entry[1]);
        Check(raw.Length > 0 && receivedRows + raw.Length <= 8192);
        var rows = raw.Select(item => TextPayload.ParseMessage(item, true)).ToArray();
        for (int i = 0; i < rows.Length; i++)
            Check(rows[i].RunId == run.Id && (i == 0 || string.CompareOrdinal(rows[i - 1].Id, rows[i].Id) < 0));
        var revision = new Revision(run, rows);
        Check(Same(revision.Data(), data));
        receivedRows += rows.Length;
        records.Add(need.Hash, revision);
        index[revision.Stamp] = need;
    }

    public SyncChat Materialize()
    {
        var runs = new List<SyncRun>();
        var messages = new List<SyncMessage>();
        var nodes = new List<HistoryNode>();
        foreach (var need in order)
        {
            if (!records.TryGetValue(need.Hash, out var revision)) throw Bad();
            Check(string.CompareOrdinal(runs.LastOrDefault()?.Id, revision.Run.Id) < 0);
            Check(messages.Count + revision.Rows.Length <= 8192);
            runs.Add(revision.Run);
            messages.AddRange(revision.Rows);
            nodes.AddRange(revision.Rows.Select(m => new HistoryNode(m.Id, m.ParentId, need.Hash)));
        }
        Check(messages.Count > 0);
        var graph = new HistoryReplica(root, nodes);
        Check(graph.Project().Visible.Count == messages.Count);
        return new SyncChat(root, title, runs, messages.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            true, files.ToArray(), Members: members.Length == 0 ? null : members,
            Snapshots: snapshots.Count == 0 ? null : snapshots);
    }
}
