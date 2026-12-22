using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public enum LibrarySource { Local, Peer, Both, Copy }
public enum LibraryField { Name, Description, Content, System, User, Assistant }

public sealed record LibraryOption(string Ref, LibrarySource Source, IReadOnlyDictionary<LibraryField, string> Fields)
{
    public bool Deleted => Fields.Count == 0;
    public bool Clear => Fields.Count == 1 && Fields.GetValueOrDefault(LibraryField.Content) == "";
    public bool Destructive => Deleted || Clear;
    public string? Name => Fields.GetValueOrDefault(LibraryField.Name);
}

public sealed record LibraryReview(string Id, string Revision, int Index, int Count, IReadOnlyList<LibraryOption> Options)
{
    public bool RemovedHere { get; init; }

    internal static LibraryReview Describe(LibraryJournal journal, LibraryRow row, int index, int count)
    {
        LibraryOption DescribeOption(string address)
        {
            var authors = row.State.Fields[0].Where(d => d.Ref == address).ToArray();
            var source = authors.Length switch
            {
                0 => LibrarySource.Copy,
                1 => authors[0].Actor == journal.Actor ? LibrarySource.Local : LibrarySource.Peer,
                _ => LibrarySource.Both
            };
            var fields = new Dictionary<LibraryField, string>();
            if (journal.Value(address) is { } data)
            {
                if (data.TryGetValue(1, out var name) || data.TryGetValue(3, out name))
                    fields.Add(LibraryField.Name, Utf8.GetString(name));
                if (data.TryGetValue(4, out var description))
                    fields.Add(LibraryField.Description, Utf8.GetString(description));
                if (data.TryGetValue(5, out var content))
                    fields.Add(LibraryField.Content, Utf8.GetString(content));
                if (data.TryGetValue(2, out var template))
                {
                    LibraryField[] roles = [LibraryField.System, LibraryField.User, LibraryField.Assistant];
                    var items = LibraryCodec.Template(template);
                    for (int i = 0; i < roles.Length; i++)
                        fields.Add(roles[i], string.Join("\n", ArrayOf(items[i]).Select(item =>
                        {
                            var pair = ArrayOf(item, 2);
                            string text = Str(pair[1]);
                            return Number(pair[0]) == 0 ? text : "{{" + text + "}}";
                        })));
                }
            }
            return new(address, source, fields);
        }
        var options = journal.Choices(row).Select(DescribeOption).OrderBy(o => o.Destructive).ThenBy(o => o.Source);
        return new(row.Id, journal.ReviewToken(row), index, count, options.ToArray()) { RemovedHere = row.Phase == 3 };
    }

    public static bool ValidRename(int kind, string name)
    {
        if (name.Length == 0) return true;
        if (kind == 1) return !string.IsNullOrWhiteSpace(name) && Utf8.GetByteCount(name) <= 4096;
        if (kind is not (2 or 3)) return false;
        try { return LibraryCodec.Name(name) == name; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException) { return false; }
    }
}
