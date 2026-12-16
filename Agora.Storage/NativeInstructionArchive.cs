using System.Text.Json;

namespace Agora.Storage;

public sealed record NativeInstructionSnapshot(IReadOnlyList<StoredInstructionFile> Memories,
    IReadOnlyList<StoredInstructionFile> Skills, string? ActiveMemory);

public static class NativeInstructionArchive
{
    public static NativeInstructionSnapshot Read(NativeArchive archive, CancellationToken token = default)
    {
        if (!archive.Categories.Contains("memories")) throw new InvalidOperationException("Memories category is missing.");
        var memories = ReadStore(archive, "memories/memory_db/", "memory_meta.json", token);
        var skills = ReadStore(archive, "memories/skill_db/", "skill_meta.json", token);
        string? active = archive.Names.Contains("memories/active_memory.md") ? archive.ReadText("memories/active_memory.md") : null;
        foreach (string name in archive.Names.Where(name => name.StartsWith("memories/", StringComparison.Ordinal)))
            if (name != "memories/active_memory.md" && !name.StartsWith("memories/memory_db/", StringComparison.Ordinal) &&
                !name.StartsWith("memories/skill_db/", StringComparison.Ordinal))
                throw new InvalidDataException("Unsupported Memories entry: " + name);
        token.ThrowIfCancellationRequested();
        return new(memories, skills, active);
    }

    private static IReadOnlyList<StoredInstructionFile> ReadStore(NativeArchive archive, string prefix, string metadataName, CancellationToken token)
    {
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (archive.Names.Contains(prefix + metadataName))
        {
            foreach (var pair in archive.ReadObject(prefix + metadataName).EnumerateObject())
            {
                if (pair.Value.ValueKind != JsonValueKind.String || !descriptions.TryAdd(InstructionFileStore.NormalizeName(pair.Name), pair.Value.GetString()!))
                    throw new InvalidDataException("Instruction metadata is invalid.");
            }
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<StoredInstructionFile>();
        foreach (string path in archive.Names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name != prefix + metadataName))
        {
            token.ThrowIfCancellationRequested();
            string name = path[prefix.Length..];
            if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Instruction archive file must be Markdown.");
            string normalized = InstructionFileStore.NormalizeName(name);
            if (!names.Add(normalized)) throw new InvalidDataException("Duplicate instruction archive identity.");
            files.Add(new(normalized, archive.ReadText(path), descriptions.GetValueOrDefault(normalized, "")));
        }
        return files;
    }

    public static IReadOnlyDictionary<string, string> Capture(InstructionFileStore memories, InstructionFileStore skills, InstructionFileStore active)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        Add("memories/memory_db/", "memory_meta.json", memories.Capture());
        Add("memories/skill_db/", "skill_meta.json", skills.Capture());
        entries["memories/active_memory.md"] = active.Capture().SingleOrDefault(file => file.Name == "active_memory.md")?.Content ?? "";
        return entries;
        void Add(string prefix, string metadata, IReadOnlyList<StoredInstructionFile> files)
        {
            foreach (var file in files) entries.Add(prefix + file.Name, file.Content);
            entries.Add(prefix + metadata, JsonSerializer.Serialize(files.Where(file => !string.IsNullOrWhiteSpace(file.Description))
                .ToDictionary(file => file.Name, file => file.Description, StringComparer.Ordinal)));
        }
    }

    public static void Restore(NativeInstructionSnapshot snapshot, InstructionFileStore memories, InstructionFileStore skills,
        InstructionFileStore active, bool replace)
    {
        var oldMemories = memories.Capture(); var oldSkills = skills.Capture(); var oldActive = active.Capture();
        try
        {
            memories.Import(snapshot.Memories, replace);
            skills.Import(snapshot.Skills, replace);
            if (replace) active.Import(snapshot.ActiveMemory is null ? [] : [new("active_memory.md", snapshot.ActiveMemory)], true);
            else if (!string.IsNullOrWhiteSpace(snapshot.ActiveMemory) &&
                string.IsNullOrEmpty(oldActive.SingleOrDefault(file => file.Name == "active_memory.md")?.Content))
                active.Import([new("active_memory.md", snapshot.ActiveMemory)], true);
        }
        catch (Exception error)
        {
            var failures = new List<Exception> { error };
            Rollback(memories, oldMemories); Rollback(skills, oldSkills); Rollback(active, oldActive);
            if (failures.Count > 1) throw new AggregateException("Memories import rollback failed.", failures);
            throw;
            void Rollback(InstructionFileStore store, IReadOnlyList<StoredInstructionFile> files)
            {
                try { store.Import(files, true); } catch (Exception rollback) { failures.Add(rollback); }
            }
        }
    }
}
