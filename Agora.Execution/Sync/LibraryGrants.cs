using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using RecordMap = System.Collections.Generic.Dictionary<int, string>;

namespace Agora.Execution.Sync;

public sealed record LibraryReview(string Id, string Revision, IReadOnlyDictionary<string,string> Options);
public sealed class LibraryGrants
{
    private readonly string root;
    private readonly ILibraryOwner owner;
    private readonly object fence = new();
    private readonly Dictionary<string, LibraryJournal> cache = new();

    internal LibraryGrants(string root, ILibraryOwner owner) => (this.root, this.owner) = (root, owner);
    private string DirectoryOf(string pair) => Path.Combine(root, Hex(Bytes(Convert.FromHexString(pair))));
    private string Grant(string pair, int kind) => Path.Combine(DirectoryOf(pair), kind + ".grant");
    internal void Negotiated(string pair)
    {
        if (!Upgraded(pair)) LibraryCodec.Save(Path.Combine(DirectoryOf(pair), "L1"), [1]);
    }
    internal bool Upgraded(string pair) => File.Exists(Path.Combine(DirectoryOf(pair), "L1"));
    private object?[] Read(string pair, int kind)
    {
        string file = Grant(pair, kind);
        return File.Exists(file) ? ArrayOf(Decode(File.ReadAllBytes(file)), 2) : [];
    }
    internal object?[][] Controls(string pair)
    {
        lock (fence) return Enumerable.Range(1, 4).Select(k => Read(pair, k)).ToArray();
    }
    public bool Enabled(string pair, int kind) => File.Exists(Grant(pair, kind));
    public (int Count, long Bytes) Preview(int kind)
    {
        var items = owner.Items(kind);
        return (items.Length, items.Sum(i => i.Content().Values.Sum(v => v.LongLength)));
    }
    public void Set(string pair, int kind, bool enabled)
    {
        lock (fence)
        {
            Check(kind is >= 1 and <= 4);
            string path = Grant(pair, kind);
            if (enabled && !File.Exists(path))
            {
                LibraryCodec.Save(path, Encode(PeerIdentity.Random(), null));
            }
            else if (!enabled && File.Exists(path)) File.Delete(path);
            if (enabled) return;
            owner.Isolate(kind, []);
            foreach (var (id, j) in cache.Where(p => p.Value.Codec.Kind == kind &&
                         Hex(Bytes(p.Value.Codec.Scope[1])) == pair).ToArray())
            {
                cache.Remove(id);
                var stage = Path.Combine(j.Codec.Folder, "partial");
                if (File.Exists(stage)) File.Delete(stage);
            }
        }
    }
    internal void Forget(string pair) { for (int i = 1; i <= 4; i++) Set(pair, i, false); }

    private bool Matches(string pair, LibraryJournal j)
    {
        var grant = Read(pair, j.Codec.Kind);
        return grant.Length == 2 && Same(Bytes(grant[0]), Bytes(j.Codec.Scope[3 + j.Actor])) &&
            grant[1] != null && Same(Bytes(grant[1]), Bytes(j.Codec.Scope[4 - j.Actor]));
    }
    private LibraryJournal Journal(string pair, int actor, int kind, object?[] mine)
    {
        object[] epoch = [1, Convert.FromHexString(pair), kind, mine[actor]!, mine[1 - actor]!];
        string id = Hex(Hash(Pack(epoch)));
        if (!cache.TryGetValue(id, out var j))
            cache[id] = j = new(new(Path.Combine(DirectoryOf(pair), id), epoch, kind), actor, owner);
        return j;
    }
    internal void Restore(PeerProfile profile)
    {
        using var peer = new PeerIdentity(profile);
        int actor = string.CompareOrdinal(Hex(peer.Id), Hex(peer.RemoteId!)) < 0 ? 0 : 1;
        for (int kind = 1; kind <= 4; kind++)
        {
            var mine = Read(peer.Pair, kind);
            if (mine.Length == 2 && mine[1] != null) Journal(peer.Pair, actor, kind, mine);
        }
    }
    internal List<LibraryJournal> Agree(string pair, int actor, object?[][] sent, object?[] remote)
    {
        lock (fence)
        {
            List<LibraryJournal> result = [];
            for (int kind = 1; kind <= 4; kind++)
            {
                var mine = sent[kind - 1];
                var theirs = ArrayOf(remote[kind - 1]);
                Check(theirs.Length is 0 or 2);
                if (mine.Length == 0) continue;
                Expect(Read(pair, kind), mine);
                if (theirs.Length == 0 || mine[1] != null && !Same(Bytes(mine[1]), Bytes(theirs[0])))
                {
                    if (mine[1] != null) Set(pair, kind, false);
                    continue;
                }
                if (mine[1] == null)
                {
                    LibraryCodec.Save(Grant(pair, kind), Encode(mine[0], Bytes(theirs[0])));
                    continue;
                }
                if (theirs[1] == null || !Same(Bytes(theirs[1]), Bytes(mine[0]))) continue;
                result.Add(Journal(pair, actor, kind, mine));
            }
            return result;
        }
    }
    internal T Guarded<T>(LibraryJournal j, Func<T> action)
    {
        lock (fence)
        {
            Check(cache.ContainsValue(j) && Matches(Hex(Bytes(j.Codec.Scope[1])), j));
            return action();
        }
    }
    private LibraryJournal? Active(string pair, int kind) => cache.Values.SingleOrDefault(j =>
        j.Codec.Kind == kind && Hex(Bytes(j.Codec.Scope[1])) == pair && Matches(pair, j));
    public int Status(string pair, int kind)
    {
        lock (fence)
        {
            var j = Active(pair, kind);
            return !Enabled(pair, kind) ? 0 : j == null ? 1 : j.Reviews().Length != 0 ? 3 : j.Failed ? 4 : 2;
        }
    }
    public LibraryReview? Review(string pair, int kind)
    {
        lock (fence)
        {
            var j = Active(pair, kind);
            if (j?.Reviews().FirstOrDefault() is not { } row) return null;
            var options = j.Choices(row);
            return new(row.Id, j.ReviewToken(row), options.ToDictionary(a => a, a => j.Value(a) is { } v ?
                string.Join("\n", v.Select(p => p.Key == 2 ? System.Text.Json.JsonSerializer.Serialize(LibraryCodec.Template(p.Value)) :
                    kind == 4 && p.Value.Length == 0 ? "Clear Active Memory on both devices" : Utf8.GetString(p.Value))) : "Delete on both devices"));
        }
    }
    public void Resolve(string pair, int kind, LibraryReview review, string choice, string name = "")
    {
        lock (fence)
        {
            var j = Active(pair, kind) ?? throw Bad();
            var row = j.Reviews().Single(r => r.Id == review.Id);
            Check(j.ReviewToken(row) == review.Revision);
            j.Resolve(row, choice, name);
        }
    }
}
