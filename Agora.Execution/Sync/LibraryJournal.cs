using System.Text.Json.Nodes;
using Agora.Storage;
using NativeLibrary = System.Collections.Generic.Dictionary<int, byte[]>;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using RecordMap = System.Collections.Generic.Dictionary<int, string>;

namespace Agora.Execution.Sync;

internal sealed record LibraryRow(string Id, string Key, LibraryReplica State,
    string Base, string Ack = "", int Phase = 0);

// Phase 1 = durable compare-and-swap intent, 2 = isolated, 3 = pending explicit removal.
internal sealed class LibraryJournal
{
    internal readonly LibraryCodec Codec;
    internal readonly int Actor;
    private readonly ILibraryOwner owner;
    private readonly SortedDictionary<string, LibraryRow> rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> revisions = new();
    private readonly Dictionary<string, string> hints = new();
    private long lastCheck;
    private readonly string cursor, directory;
    private int Kind => Codec.Kind;
    internal bool Failed { get; private set; }

    private readonly LibraryBindings? bindings;

    internal LibraryJournal(LibraryCodec codec, int actor, ILibraryOwner owner, string? pairDirectory = null)
    {
        (Codec, Actor, this.owner) = (codec, actor, owner);
        cursor = Path.Combine(codec.Folder, "cursor");
        directory = Path.Combine(codec.Folder, "rows");
        foreach (var file in Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.row") : [])
        {
            string id = Path.GetFileNameWithoutExtension(file);
            var f = ArrayOf(Decode(File.ReadAllBytes(file)), 5);
            rows[id] = new(id, Str(f[1]), Codec.Parse(id, Bytes(f[0], -1)), Str(f[2]), Str(f[3]), (int)Number(f[4]));
        }
        if (pairDirectory != null) bindings = LibraryBindings.Open(pairDirectory, codec, rows.Values);
        Isolate();
    }
    private void Isolate()
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Values.Where(r => r.Phase == 2))
        {
            blocked.Add(row.Key);
            if (Kind is 2 or 3)
                foreach (var address in row.State.Values(0).Append(row.Base))
                    if (Value(address) is { } file) blocked.Add(Utf8.GetString(file[3]).Normalize());
        }
        owner.Isolate(Kind, blocked);
    }
    internal byte[] Data(LibraryRow row) => Codec.State(row.Id, row.State);
    internal string Revision(LibraryRow row)
    {
        if (!ReferenceEquals(rows.GetValueOrDefault(row.Id), row)) return Hex(Hash(Data(row)));
        if (!revisions.TryGetValue(row.Id, out var value)) revisions[row.Id] = value = Hex(Hash(Data(row)));
        return value;
    }
    internal string ReviewToken(LibraryRow row) => Hex(Hash(Encode(Revision(row), row.Base, row.Key, row.Phase)));
    private LibraryRow Save(LibraryRow row)
    {
        // Publish the identity before an offer or a native write can escape this journal.
        bindings?.Bind(row.Id, row.Key);
        LibraryCodec.Save(Path.Combine(directory, row.Id + ".row"), Encode(Data(row), row.Key, row.Base, row.Ack, row.Phase));
        var previous = rows.GetValueOrDefault(row.Id);
        rows[row.Id] = row;
        revisions.Remove(row.Id);
        if (previous?.Phase == 2 || row.Phase == 2) Isolate();
        if (previous?.Base != row.Base || previous.Phase != row.Phase) hints.Remove(row.Key);
        return row;
    }
    internal NativeLibrary? Value(string address) => address == LibraryCodec.Deleted ? null :
        Codec.Recovery(address)?.ToDictionary(p => p.Key, p => Codec.Load(p.Value));
    private RecordMap Capture(LibraryItem item) => item.Content().ToDictionary(p => p.Key, p => Codec.Put(p.Key == 2 ? 2 : 1, p.Value));
    private string Current(string key) => owner.Items(Kind).SingleOrDefault(i => i.Key == key) is { } item
        ? Codec.Life(Capture(item)) : LibraryCodec.Deleted;
    private LibraryRow Finish(LibraryRow row)
    {
        if (Codec.Conflict(row.State)) return Save(row with { Phase = 2 });
        string target = Codec.Life(Codec.Project(row.State)), current = Current(row.Key);
        if (current != target)
        {
            if (current != row.Base) return Save(row with { Base = current, Phase = 2 });
            try { owner.Publish(Kind, row.Key, Value(current), Value(target)); }
            catch (LibraryNameCollision) { return Save(row with { Phase = 2 }); }
        }
        return Save(row with { Base = target, Phase = 0 });
    }
    internal void Scan()
    {
        Failed = false;
        foreach (var row in rows.Values.Where(r => r.Phase == 1).ToArray()) Attempt(() => Finish(row));
        long now = Environment.TickCount64;
        if (lastCheck == 0 || now - lastCheck > 60000) { hints.Clear(); lastCheck = now; }
        var items = owner.Items(Kind).ToDictionary(i => i.Key);
        var index = rows.Values.Where(r => r.Base != LibraryCodec.Deleted || r.Phase != 0 || Kind == 4).ToDictionary(r => r.Key);
        foreach (var (key, item) in items) Attempt(() =>
        {
            var old = index.GetValueOrDefault(key);
            if (old != null && old.Phase is not (0 or 3))
            {
                if (old.Phase == 2)
                {
                    var current = Codec.Life(Capture(item));
                    if (current != old.Base) Save(old with { Base = current });
                }
                return;
            }
            if (item.Stamp.Length > 0 && hints.GetValueOrDefault(key) == item.Stamp) return;
            var rec = Capture(item);
            string life = Codec.Life(rec);
            if (life != old?.Base)
            {
                var id = old?.Id ?? bindings?.Id(key) ?? (Kind == 4 ? LibraryCodec.ActiveId : Hex(PeerIdentity.Random()));
                Check(old != null || !rows.ContainsKey(id));
                if (Kind == 4 && old != null && life == EmptyLife())
                {
                    if (old.Phase != 3) Save(old with { Phase = 3 });
                    return;
                }
                var state = (old?.State ?? new LibraryReplica()).Write(Actor, rec, life);
                Codec.Validate(Codec.Parse(id, Codec.State(id, state)));
                Save(new(id, key, state, life));
            }
            else if (old.Phase == 3) Save(old with { Phase = 0 });
            hints[key] = item.Stamp;
        });
        foreach (var (key, row) in index)
            if (!items.ContainsKey(key) && row.Base != LibraryCodec.Deleted)
            {
                if (row.Phase == 0) Save(row with { Phase = 3 });
                if (row.Phase == 2) Save(row with { Base = LibraryCodec.Deleted });
            }
    }
    private void Attempt(Action action)
    {
        try { action(); } catch (Exception e) when (e is not OperationCanceledException) { Failed = true; }
    }
    internal LibraryRow[] Reviews() => rows.Values.Where(r => r.Phase >= 2).ToArray();
    private string auditAfter = "";
    private string nextDigest = "";
    private long auditTime;
    private readonly HashSet<string> repair = new();
    internal object[] RepairRequests()
    {
        if (rows.Count == 0) return [];
        var candidates = rows.Keys.Where(k => string.CompareOrdinal(k, auditAfter) > 0)
            .Concat(rows.Keys.Where(k => string.CompareOrdinal(k, auditAfter) <= 0)).Take(16).ToArray();
        long now = Environment.TickCount64;
        bool verify = auditTime == 0 || now - auditTime >= 60000;
        if (verify) nextDigest = rows.Keys.FirstOrDefault(k => string.CompareOrdinal(k, nextDigest) > 0) ?? rows.Keys.First();
        foreach (var id in (verify ? candidates.Append(nextDigest).Distinct() : candidates))
        {
            try
            {
                foreach (var address in Codec.Refs(rows[id].State))
                {
                    var file = new FileInfo(Codec.PathOf(address));
                    if (!file.Exists || file.Length != (int)LibraryCodec.Ref(address)[1]) throw Bad();
                    if (verify && id == nextDigest || repair.Contains(id)) Codec.Load(address);
                }
                repair.Remove(id);
            }
            catch (Exception error) when (error is IOException or InvalidDataException) { repair.Add(id); }
        }
        if (verify) auditTime = now;
        auditAfter = candidates[^1];
        return repair.Take(16).Select(id => (object)Convert.FromHexString(id)).ToArray();
    }
    internal void Reoffer(object?[] requested)
    {
        Check(requested.Length <= 16);
        foreach (var entry in requested)
            if (rows.TryGetValue(Hex(Bytes(entry)), out var row) && row.Ack.Length != 0)
                Save(row with { Ack = "" });
    }
    internal LibraryRow[] Page()
    {
        var last = File.Exists(cursor) ? File.ReadAllText(cursor) : "";
        return rows.Values.Where(r => !repair.Contains(r.Id) && r.Phase is not (1 or 3) && r.Ack != Revision(r))
            .OrderBy(r => string.CompareOrdinal(r.Id, last) <= 0).Take(32).ToArray();
    }
    internal void Advance(string id) => LibraryCodec.Save(cursor, Utf8.GetBytes(id));
    internal void Ack(string id, string offered)
    {
        if (rows.TryGetValue(id, out var row) && row.Ack != offered && Revision(row) == offered) Save(row with { Ack = offered });
    }
    internal LibraryRow Receive(string id, LibraryReplica remote)
    {
        Codec.Validate(remote);
        var old = rows.GetValueOrDefault(id);
        Check(old?.Phase is not (1 or 3));
        var local = old?.State ?? new LibraryReplica();
        Check(remote.Clock[Actor] <= local.Clock[Actor]);
        var merged = local.Join(remote);
        Codec.Validate(merged);
        string received = Hex(Hash(Codec.State(id, remote)));
        string? retained = old == null ? bindings?.Key(id) : null;
        if (retained != null) Check(!owner.Items(Kind).Any(i => i.Key == retained));
        string key = old?.Key ?? retained ?? (Kind switch { 1 => Guid.NewGuid().ToString(), 4 => "active", _ => Hex(PeerIdentity.Random()) });
        if (old != null && Hex(Hash(Codec.State(id, merged))) == Revision(old))
        {
            if (Revision(old) == received) Ack(id, received);
            return rows[id];
        }
        bool collision = Kind == 1 && (old == null || old.Phase == 2 && old.Base == LibraryCodec.Deleted)
            && merged.Values(1).Any(title => owner.Items(1).Any(i => i.Key != key && Same(i.Content()[1], Codec.Load(title))));
        var incoming = Save(new(id, key, merged, old?.Base ?? LibraryCodec.Deleted, received, collision ? 2 : 1));
        return collision ? incoming : Finish(incoming);
    }
    private string EmptyLife() => Codec.Life(new RecordMap { [5] = Codec.Put(1, []) });
    internal IEnumerable<string> Choices(LibraryRow row) => row.State.Values(0).Concat(Kind != 4
        ? new[] { row.Base, LibraryCodec.Deleted } : row.Phase == 3 ? [EmptyLife()] : row.Base != LibraryCodec.Deleted ? [row.Base] : Array.Empty<string>()).Distinct();
    internal void Resolve(LibraryRow row, string choice, string name = "")
    {
        Check(rows[row.Id] == row && row.Phase >= 2);
        string current = Current(row.Key);
        Check(current == row.Base || row.Phase == 3 && (current == LibraryCodec.Deleted || Kind == 4 && current == EmptyLife()));
        Check(Choices(row).Contains(choice));
        if (choice == LibraryCodec.Deleted) Codec.Life(null);
        var selected = Codec.Recovery(choice);
        if (name.Length > 0 && selected != null)
        {
            Check(Kind is 1 or 2 or 3 && !string.IsNullOrWhiteSpace(name) && Utf8.GetByteCount(name) <= 4096);
            selected[Kind == 1 ? 1 : 3] = Codec.Put(1, Utf8.GetBytes(Kind == 1 ? name : LibraryCodec.Name(name)));
        }
        var state = row.State.Write(Actor, selected, Codec.Life(selected), true);
        Finish(Save(row with { State = state, Base = current, Phase = 1 }));
    }
}
