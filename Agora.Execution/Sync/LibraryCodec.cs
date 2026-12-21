using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using RecordMap = System.Collections.Generic.Dictionary<int, string>;

namespace Agora.Execution.Sync;

internal sealed class LibraryCodec(string folder, object[] scope, int kind)
{
    internal static readonly string ActiveId = new('0', 64);
    internal string Folder => folder;
    internal object[] Scope => scope;
    internal int Kind => kind;
    internal readonly int[] Tags = kind switch { 1 => [1,2], 2 or 3 => [3,4,5], 4 => [5], _ => throw Bad() };
    internal static readonly string Deleted = Address(0, Encode(0));
    internal static string Address(int type, byte[] data)
    {
        Check(data.Length <= Limit);
        return FormattableString.Invariant($"{type}:{data.Length}:{Hex(Hash(data))}");
    }
    internal static object[] Ref(string s)
    {
        var p = s.Split(':');
        return [int.Parse(p[0]), int.Parse(p[1]), Convert.FromHexString(p[2])];
    }
    internal static string ReadRef(object? input, int tag)
    {
        var row = ArrayOf(input, 3);
        int type = tag switch { 0 => 0, 2 => 2, _ => 1 };
        Expect(row[0], type);
        int limit = tag switch { 0 or 1 => 4096, 3 => 240, 4 => 16384, _ => Limit };
        Check(Number(row[1]) >= 0 && Number(row[1]) <= limit);
        return FormattableString.Invariant($"{type}:{Number(row[1])}:{Hex(Bytes(row[2]))}");
    }
    internal static string Name(string name)
    {
        Check(name.EndsWith(".md", StringComparison.Ordinal) && Utf8.GetByteCount(name) <= 240 &&
            !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
            Agora.Storage.InstructionFileStore.NormalizeName(name) == name);
        string stem = name[..^3];
        Check(stem.Trim() == stem && !System.Text.RegularExpressions.Regex.IsMatch(
            stem.Split('.')[0].TrimEnd().ToUpperInvariant(), "^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$"));
        return name;
    }
    internal static object?[] Template(byte[] data)
    {
        var roles = ArrayOf(Decode(data, true, Limit), 3);
        Check(roles.Sum(r => ArrayOf(r).Length) <= 4096);
        for (int i = 0; i < 3; i++)
        {
            int slots = 0;
            foreach (var item in ArrayOf(roles[i]))
            {
                var f = ArrayOf(item, 2);
                Check(Number(f[0]) is 0 or 1 && f[1] is string);
                if (Number(f[0]) == 1 && Str(f[1]) == "prompt") slots++;
            }
            if (i > 0) Check(slots == 1);
        }
        return roles;
    }
    internal object[] Key(string id) => [scope, Convert.FromHexString(id)];
    internal byte[] State(string id, LibraryReplica r) => Encode(Key(id), r.Clock.Cast<object>().ToArray(),
        r.Fields.OrderBy(p => p.Key).Select(p => new object[] { p.Key,
            p.Value.Select(d => new object[] { d.Actor, d.Counter, Ref(d.Ref) }).ToArray() }).ToArray());
    internal LibraryReplica Parse(string id, byte[] data)
    {
        Check(data.Length <= 65536 && (kind == 4) == (id == ActiveId));
        var row = ArrayOf(Decode(data), 3);
        Expect(row[0], Key(id));
        var map = new Dictionary<int, LibraryDot[]>();
        foreach (var (tag, value) in Tags.Prepend(0).Zip(ArrayOf(row[2], Tags.Length + 1)))
        {
            var reg = ArrayOf(value, 2);
            Expect(reg[0], tag);
            map[tag] = ArrayOf(reg[1]).Select(x => {
                var d = ArrayOf(x, 3);
                return new LibraryDot(checked((int)Number(d[0])), Number(d[1]), ReadRef(d[2], tag));
            }).ToArray();
        }
        return new(ArrayOf(row[1], 2).Select(Number).ToArray(), map);
    }
    internal string PathOf(string address)
    {
        string name = address.Split(':')[2];
        Check(name.Length == 64 && Hex(Convert.FromHexString(name)) == name);
        return Path.Combine(folder, "blobs", name);
    }
    internal byte[] Load(string address)
    {
        string path = PathOf(address);
        Check(new FileInfo(path).Length <= Limit);
        var data = File.ReadAllBytes(path);
        Check(Address(address[0]-'0', data) == address);
        return data;
    }
    internal bool Has(string address)
    {
        try { Load(address); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return false; }
    }
    internal string Put(int type, byte[] data)
    {
        string address = Address(type, data);
        if (!Has(address)) Save(PathOf(address), data);
        return address;
    }
    internal string Life(RecordMap? record) => Put(0, record == null ? Encode(0) :
        Encode(1, Tags.Select(t => new object[] { t, Ref(record[t]) }).ToArray()));
    internal RecordMap? Recovery(string address)
    {
        var row = Decode(Load(address));
        if (address == Deleted) return null;
        Check(row.Length == 2 && Number(row[0]) == 1);
        return Tags.Zip(ArrayOf(row[1], Tags.Length)).ToDictionary(p => p.First, p => {
            var x = ArrayOf(p.Second, 2);
            Expect(x[0], p.First);
            return ReadRef(x[1], p.First);
        });
    }
    internal HashSet<string> Refs(LibraryReplica r)
    {
        var refs = r.Fields.Values.SelectMany(x => x).Select(x => x.Ref).ToHashSet();
        foreach (string s in r.Values(0)) if (Has(s) && Recovery(s) is { } record) refs.UnionWith(record.Values);
        return refs;
    }
    internal void Validate(LibraryReplica r)
    {
        var lives = r.Fields[0];
        foreach (var dot in lives)
        {
            var rec = Recovery(dot.Ref);
            Check(rec != null || kind != 4);
            foreach (int tag in Tags)
            {
                var entry = r.Fields[tag].SingleOrDefault(x => x.Actor == dot.Actor && x.Counter == dot.Counter);
                if (entry != null) Check(rec != null && rec[tag] == entry.Ref);
                if (rec != null) ValidateField(tag, rec[tag]);
            }
        }
        foreach (int tag in Tags)
        {
            var values = r.Values(tag);
            if (lives.All(d => d.Ref != Deleted)) Check(values.Length > 0);
            if (lives.All(d => d.Ref == Deleted)) Check(values.Length == 0);
            foreach (string value in values) ValidateField(tag, value);
        }
    }
    private void ValidateField(int tag, string address)
    {
        var data = Load(address);
        if (tag == 2) Template(data);
        else
        {
            var text = Utf8.GetString(data);
            if (tag == 3) Name(text);
        }
    }
    internal bool Conflict(LibraryReplica r) => r.Values(0).Contains(Deleted) && r.Values(0).Length > 1 ||
        Tags.Any(t => r.Values(t).Length > 1);
    internal RecordMap? Project(LibraryReplica r)
    {
        Check(!Conflict(r));
        return r.Values(0).Contains(Deleted) ? null : Tags.ToDictionary(t => t, t => r.Values(t).Single());
    }
    internal static void Save(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(data);
                file.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }
}
