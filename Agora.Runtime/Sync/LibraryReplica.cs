namespace Agora.Runtime.Sync;

public sealed record LibraryDot(int Actor, long Counter, string Ref);

/// <summary>One object-local observed-remove map. Values are typed content addresses.</summary>
public sealed class LibraryReplica
{
    public long[] Clock { get; }
    public IReadOnlyDictionary<int, LibraryDot[]> Fields { get; }

    public LibraryReplica() : this([0, 0], new Dictionary<int, LibraryDot[]>()) { }

    public LibraryReplica(long[] clock, IReadOnlyDictionary<int, LibraryDot[]> fields)
    {
        if (clock.Length != 2 || clock.Any(c => c < 0) || (fields.Count == 0) != clock.All(c => c == 0) ||
            fields.Count > 0 && (!fields.TryGetValue(0, out var life) || life.Length == 0)) throw new InvalidDataException();
        Clock = clock.ToArray();
        Fields = fields.ToDictionary(p => p.Key, p => p.Value.ToArray());
        foreach (var (tag, entries) in Fields)
        {
            if (tag is < 0 or > 5 || !entries.Select(e => e.Actor).SequenceEqual(entries.Select(e => e.Actor).Distinct().Order()))
                throw new InvalidDataException();
            foreach (var d in entries)
                if (d.Actor is < 0 or > 1 || d.Counter <= 0 || d.Counter > Clock[d.Actor] ||
                    tag == 0 && d.Counter != Clock[d.Actor]) throw new InvalidDataException();
        }
    }

    public string[] Values(int tag) => (Fields.GetValueOrDefault(tag) ?? []).Select(d => d.Ref).Distinct().ToArray();

    public LibraryReplica Write(int actor, IReadOnlyDictionary<int,string>? record, string life, bool resolve = false)
    {
        long[] v = Clock.ToArray();
        checked { v[actor]++; }
        LibraryDot[] Dot(string value) => [new(actor, v[actor], value)];
        var map = new Dictionary<int, LibraryDot[]> { [0] = Dot(life) };
        foreach (int tag in Fields.Keys.Union(record?.Keys ?? []).Where(t => t != 0))
        {
            string? value = record?.GetValueOrDefault(tag);
            map[tag] = value == null ? [] : !resolve && Values(tag).SequenceEqual([value]) ? Fields[tag] : Dot(value);
        }
        return new(v, map);
    }

    public LibraryReplica Join(LibraryReplica other)
    {
        var map = new Dictionary<int, LibraryDot[]>();
        foreach (int tag in Fields.Keys.Union(other.Fields.Keys))
        {
            var x = Fields.GetValueOrDefault(tag) ?? Array.Empty<LibraryDot>();
            var y = other.Fields.GetValueOrDefault(tag) ?? Array.Empty<LibraryDot>();
            if (Clock.SequenceEqual(other.Clock) && !x.SequenceEqual(y) ||
                x.Any(d => y.Any(e => e.Actor == d.Actor && e.Counter == d.Counter && e != d)))
                throw new InvalidDataException();
            map[tag] = x.Where(d => y.Contains(d) || d.Counter > other.Clock[d.Actor])
                .Concat(y.Where(d => d.Counter > Clock[d.Actor])).OrderBy(d => d.Actor).ToArray();
        }
        return new([Math.Max(Clock[0], other.Clock[0]), Math.Max(Clock[1], other.Clock[1])], map);
    }
}
