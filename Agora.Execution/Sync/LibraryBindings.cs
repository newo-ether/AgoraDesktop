using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Only the pairing, category and native handle identify an item across grants.
// Grant epochs still own every clock, receipt, transfer and content reference.
internal sealed class LibraryBindings(string directory)
{
    private readonly Dictionary<string, string> byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> byId = new(StringComparer.Ordinal);

    internal string? Id(string key) => byKey.GetValueOrDefault(key);
    internal string? Key(string id) => byId.GetValueOrDefault(id);

    private void Index(string id, string key)
    {
        Check(id != LibraryCodec.ActiveId && key.Length > 0);
        byKey.Add(key, id);
        byId.Add(id, key);
    }

    internal void Bind(string id, string key)
    {
        if (Id(key) == id) return;
        Check(id != LibraryCodec.ActiveId && key.Length > 0 && !byId.ContainsKey(id) && !byKey.ContainsKey(key));
        LibraryCodec.Save(Path.Combine(directory, id + ".link"), Encode(Convert.FromHexString(id), key));
        Index(id, key);
    }

    private static string Marker(string pair, int kind) => Path.Combine(pair, "bindings", kind + ".current");

    // A restored archive can reuse a local handle for unrelated data.
    internal static void Reset(string pair, int kind)
    {
        if (kind != 4) LibraryCodec.Save(Marker(pair, kind), PeerIdentity.Random());
    }

    internal static LibraryBindings? Open(string pair, LibraryCodec codec, ICollection<LibraryRow> current)
    {
        if (codec.Kind == 4) return null;
        string marker = Marker(pair, codec.Kind);
        bool existing = File.Exists(marker);
        byte[] generation = existing ? Bytes(File.ReadAllBytes(marker)) : PeerIdentity.Random();
        var path = Path.Combine(pair, "bindings", codec.Kind.ToString(), Hex(generation));
        var result = new LibraryBindings(path);
        if (existing)
        {
            if (Directory.Exists(path))
                foreach (string file in Directory.EnumerateFiles(path, "*.link"))
                {
                    var entry = ArrayOf(Decode(File.ReadAllBytes(file)), 2);
                    string id = Hex(Bytes(entry[0]));
                    Check(id == Path.GetFileNameWithoutExtension(file));
                    result.Index(id, Str(entry[1]));
                }
        }
        else if (current.Count == 0) result.Recover(pair, codec);
        foreach (var row in current.Where(r => r.Base != LibraryCodec.Deleted || r.Phase != 0))
            result.Bind(row.Id, row.Key);
        // Publish the generation last. Partial migrations are never authoritative.
        if (!existing) LibraryCodec.Save(marker, generation);
        return result;
    }

    // Older builds may already have stopped sharing. Only import one-to-one bindings
    // from private journal headers. Timestamps cannot establish which object is which.
    private void Recover(string pair, LibraryCodec codec)
    {
        var evidence = new HashSet<(string Id, string Key)>();
        foreach (var epoch in Directory.EnumerateDirectories(pair))
        {
            string folder = Path.GetFileName(epoch);
            var rows = Path.Combine(epoch, "rows");
            if (folder.Length != 64 || !Directory.Exists(rows)) continue;
            foreach (string file in Directory.EnumerateFiles(rows, "*.row"))
            {
                var entry = ArrayOf(Decode(File.ReadAllBytes(file)), 5);
                var state = ArrayOf(Decode(Bytes(entry[0], -1)), 3);
                var objectKey = ArrayOf(state[0], 2);
                var scope = ArrayOf(objectKey[0], 5);
                if (Number(scope[2]) != codec.Kind) break;
                Expect(scope[..3], codec.Scope[..3]);
                Check(Hex(Hash(Pack(scope))) == folder);
                string id = Hex(Bytes(objectKey[1]));
                Check(id == Path.GetFileNameWithoutExtension(file));
                if (Str(entry[2]) != LibraryCodec.Deleted) evidence.Add((id, Str(entry[1])));
            }
        }
        var keys = evidence.ToLookup(e => e.Key);
        var ids = evidence.ToLookup(e => e.Id);
        foreach (var (id, key) in evidence)
            if (keys[key].Count() == 1 && ids[id].Count() == 1) Bind(id, key);
    }
}
