using System.Text;
using System.Text.Json;

namespace Agora.Storage;

public sealed record StoredInstructionFile(string Name, string Content, string Description = "");
public sealed record SavedInstructionFile(string Name, string Description);

// Shared safe storage mechanics; Memory and Skills remain separate instances and directories.
public sealed class InstructionFileStore
{
    private readonly string root;
    private readonly string[] protectedDirectories;
    private readonly string metadata;
    private readonly object gate = new();
    public volatile HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase);
    public bool Available(string name) => BlockedNames.Count == 0 ||
        !BlockedNames.Contains(NormalizeName(name).Normalize());
    public IEnumerable<SavedInstructionFile> AvailableFiles() => List().Where(f => Available(f.Name));

    public event Action? CatalogChanged;
    public event Action<string, string?>? LibraryMoved;
    public T WithSnapshot<T>(Func<T> action) { lock (gate) return action(); }
    public long ModifiedTicks(string name) { lock (gate) return File.GetLastWriteTimeUtc(FilePath(name)).Ticks; }
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public InstructionFileStore(string directory, string metadataName) : this(directory, metadataName, null) { }

    public InstructionFileStore(string directory, string metadataName, string? dataRoot)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Instruction store root must be absolute.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (dataRoot != null && !Path.IsPathFullyQualified(dataRoot)) throw new ArgumentException("Data root must be absolute.");
        var boundary = dataRoot is null ? Path.GetPathRoot(root)! : Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var chain = new Stack<string>();
        for (var node = new DirectoryInfo(root); node != null; node = node.Parent)
        {
            chain.Push(node.FullName);
            if (HostFileSystem.Comparer.Equals(node.FullName, boundary)) break;
        }
        if (!HostFileSystem.Comparer.Equals(chain.Peek(), boundary)) throw new ArgumentException("Instruction store is outside the data directory.");
        protectedDirectories = chain.ToArray();
        metadata = Path.Combine(root, metadataName);
        if (Path.GetDirectoryName(metadata) != root) throw new ArgumentException("Metadata must belong to its store.");
    }

    public IReadOnlyList<SavedInstructionFile> List()
    {
        lock (gate)
        {
            CheckRoot();
            if (!Directory.Exists(root)) return [];
            var descriptions = Descriptions();
            return Directory.EnumerateFiles(root, "*.md").Select(Path.GetFileName).Select(name =>
            {
                var normalized = NormalizeName(name!);
                CheckFile(Path.Combine(root, normalized));
                return new SavedInstructionFile(normalized, descriptions.GetValueOrDefault(normalized, ""));
            }).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        }
    }

    public IReadOnlyList<StoredInstructionFile> Capture()
    {
        lock (gate) return List().Select(item => new StoredInstructionFile(item.Name, Read(item.Name), item.Description)).ToArray();
    }

    public void Import(IReadOnlyList<StoredInstructionFile> files, bool replace)
    {
        lock (gate)
        {
            var imported = new Dictionary<string, StoredInstructionFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                string name = NormalizeName(file.Name);
                if (!imported.TryAdd(name, file with { Name = name })) throw new InvalidDataException("Duplicate instruction file identity.");
                _ = Utf8.GetBytes(file.Content);
            }
            var original = Capture();
            var desired = replace ? imported : original.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
            if (!replace) foreach (var pair in imported) desired.TryAdd(pair.Key, pair.Value);
            try { Publish(desired.Values.ToArray()); }
            catch (Exception error)
            {
                try { Publish(original); }
                catch (Exception rollback) { throw new AggregateException("Instruction import and rollback failed.", error, rollback); }
                throw;
            }
        }
        CatalogChanged?.Invoke();
    }

    private void Publish(IReadOnlyList<StoredInstructionFile> files)
    {
        var names = files.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var obsolete = List().Where(item => !names.Contains(item.Name)).ToArray();
        foreach (var file in files) AtomicWrite(FilePath(file.Name), file.Content);
        WriteDescriptions(files.Where(item => !string.IsNullOrWhiteSpace(item.Description))
            .ToDictionary(item => item.Name, item => item.Description, StringComparer.OrdinalIgnoreCase));
        foreach (var file in obsolete) File.Delete(FilePath(file.Name));
    }

    public string Catalog() => string.Join("\n", AvailableFiles().Select(item =>
        ("- " + item.Name + (item.Description.Trim() is { Length: > 0 } text ? ": " + text : ""))
            .Replace('\n', ' ').Replace('\r', ' ').Replace("<", "&lt;").Replace(">", "&gt;")));
    public string SkillCatalog()
    {
        var skills = AvailableFiles().ToList();
        if (skills.Count == 0) return "";
        var catalog = new StringBuilder("<available_skills>\n")
            .Append("Use the skill file tools to read a relevant skill before following it. Only names and descriptions are preloaded.\n");
        foreach (var skill in skills)
        {
            catalog.Append("- ").Append(skill.Name);
            if (!string.IsNullOrWhiteSpace(skill.Description))
                catalog.Append(": ").Append(skill.Description.ReplaceLineEndings(" ").Trim());
            catalog.Append('\n');
        }
        return catalog.Append("</available_skills>").ToString();
    }

    public string Read(string name)
    {
        lock (gate) return File.ReadAllText(FilePath(name), Utf8);
    }
    public void Create(string name, string content, string description = "")
    {
        lock (gate)
        {
            var path = FilePath(name);
            if (File.Exists(path)) throw new IOException("Instruction file already exists.");
            AtomicWrite(path, content, overwrite: false);
            try { SetDescription(Path.GetFileName(path), description); }
            catch { File.Delete(path); throw; }
        }
        CatalogChanged?.Invoke();
    }
    public bool Edit(string name, string operation, string? content = null, string? oldString = null,
        string? newString = null, string? newName = null, string? description = null)
    {
        lock (gate)
        {
            var path = FilePath(name);
            if (!File.Exists(path)) throw new FileNotFoundException("Instruction file is missing.");
            switch (operation)
            {
                case "replace": AtomicWrite(path, content ?? throw new ArgumentException("Replacement content is required.")); break;
                case "patch":
                    if (string.IsNullOrEmpty(oldString)) throw new ArgumentException("Patch match must not be empty.");
                    var original = File.ReadAllText(path, Utf8);
                    var at = original.IndexOf(oldString, StringComparison.Ordinal);
                    if (at < 0 || original.IndexOf(oldString, at + oldString.Length, StringComparison.Ordinal) >= 0)
                        throw new ArgumentException("Patch match must occur exactly once.");
                    AtomicWrite(path, original[..at] + (newString ?? throw new ArgumentException("Patch replacement is required.")) + original[(at + oldString.Length)..]);
                    break;
                case "rename":
                    var target = FilePath(newName ?? throw new ArgumentException("Rename target is required."));
                    if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase)) return false;
                    if (File.Exists(target)) throw new IOException("Rename target already exists.");
                    var descriptions = Descriptions();
                    descriptions.Remove(Path.GetFileName(path), out var savedDescription);
                    if (!string.IsNullOrEmpty(savedDescription)) descriptions[Path.GetFileName(target)] = savedDescription;
                    File.Move(path, target, overwrite: false);
                    try { WriteDescriptions(descriptions); }
                    catch { File.Move(target, path, overwrite: false); throw; }
                    LibraryMoved?.Invoke(Path.GetFileName(path), Path.GetFileName(target));
                    break;
                case "describe":
                    if (!SetDescription(Path.GetFileName(path), description ?? throw new ArgumentException("Description is required."))) return false;
                    break;
                default: throw new ArgumentException("Unknown instruction edit operation.");
            }
        }
        CatalogChanged?.Invoke();
        return true;
    }
    public void Delete(string name) => Delete(name, null, null);

    public void Delete(StoredInstructionFile expected, long modifiedTicks) =>
        Delete(expected.Name, expected, modifiedTicks);

    private void Delete(string name, StoredInstructionFile? expected, long? modifiedTicks)
    {
        lock (gate)
        {
            var path = FilePath(name);
            if (!File.Exists(path)) throw new FileNotFoundException("Instruction file is missing.");
            var descriptions = Descriptions();
            var file = Path.GetFileName(path);
            if (expected != null && (File.GetLastWriteTimeUtc(path).Ticks != modifiedTicks ||
                expected.Content != File.ReadAllText(path, Utf8) ||
                expected.Description != descriptions.GetValueOrDefault(file, "")))
                throw new InvalidOperationException("The instruction file changed before deletion. Reopen the list and try again.");
            bool removed = descriptions.Remove(file, out var description);
            if (removed) WriteDescriptions(descriptions);
            try { File.Delete(path); }
            catch (Exception failure) when (removed)
            {
                descriptions[file] = description!;
                try { WriteDescriptions(descriptions); }
                catch (Exception rollback) { throw new AggregateException("Instruction delete and rollback failed.", failure, rollback); }
                throw;
            }
            LibraryMoved?.Invoke(file, null);
        }
        CatalogChanged?.Invoke();
    }

    private Dictionary<string, string> Descriptions()
    {
        CheckFile(metadata);
        if (!File.Exists(metadata)) return new(StringComparer.OrdinalIgnoreCase);
        try { return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(metadata, Utf8)) ?? [], StringComparer.OrdinalIgnoreCase); }
        catch (JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }
    private bool SetDescription(string name, string description)
    {
        var descriptions = Descriptions();
        if (string.IsNullOrWhiteSpace(description))
        {
            if (!descriptions.Remove(name)) return false;
        }
        else
        {
            if (descriptions.GetValueOrDefault(name) == description) return false;
            descriptions[name] = description;
        }
        WriteDescriptions(descriptions);
        return true;
    }
    private void WriteDescriptions(Dictionary<string, string> values) => AtomicWrite(metadata, JsonSerializer.Serialize(values));
    public static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name != name.Trim() || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(char.IsControl) ||
            name.AsSpan().IndexOfAny("<>:\"/\\|?*") >= 0)
            throw new ArgumentException("Instruction name must be a single file name.");
        var normalized = name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name[..^3] + ".md" : name + ".md";
        var stem = normalized[..^3];
        if (stem.Length == 0 || stem.EndsWith('.') || stem.EndsWith(' ') || stem is "." or ".." ||
            new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }
                .Contains(stem.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Instruction name is not safe on Windows.");
        return normalized;
    }
    private string FilePath(string name)
    {
        CheckRoot();
        var path = Path.GetFullPath(Path.Combine(root, NormalizeName(name)));
        if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Instruction path escapes its store.");
        CheckFile(path);
        return path;
    }
    private void CheckRoot()
    {
        // The OS owns the prefix above the supplied data directory (e.g. /home
        // on Fedora Atomic). Neither the data directory nor a store may be a link.
        foreach (string directory in protectedDirectories)
            if (IsLink(new DirectoryInfo(directory))) throw new IOException("Instruction stores cannot traverse links.");
    }
    private static bool IsLink(FileSystemInfo entry)
    {
        var flags = entry.Attributes;
        return flags != (FileAttributes)(-1) && flags.HasFlag(FileAttributes.ReparsePoint);
    }

    private static void CheckFile(string path)
    {
        if (IsLink(new FileInfo(path)))
            throw new IOException("Instruction files cannot be links.");
    }
    private void AtomicWrite(string path, string content, bool overwrite = true)
    {
        CheckRoot();
        CheckFile(path);
        Directory.CreateDirectory(root);
        var temporary = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Utf8.GetBytes(content));
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task CreateFromMarkdownAsync(string name, Stream input, CancellationToken cancellationToken = default)
    {
        const int maximumBytes = 1_048_576;
        ArgumentNullException.ThrowIfNull(input);
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select a Markdown (.md) file.", nameof(name));
        string normalized = NormalizeName(name);
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximumBytes + 1 - (int)content.Length)), cancellationToken);
            if (read == 0) break;
            content.Write(buffer, 0, read);
            if (content.Length > maximumBytes) throw new InvalidDataException("Skill file must be 1 MB or smaller.");
        }
        string text = Utf8.GetString(content.GetBuffer(), 0, (int)content.Length);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        cancellationToken.ThrowIfCancellationRequested();
        Create(normalized, text, "");
    }

    // A settings editor saves one frozen draft; stale edits and duplicate targets never partially write.
    public StoredInstructionFile ReadFile(string name)
    {
        lock (gate)
        {
            string path = FilePath(name);
            return new(Path.GetFileName(path), File.ReadAllText(path, Utf8), Descriptions().GetValueOrDefault(Path.GetFileName(path), ""));
        }
    }

    public void Save(StoredInstructionFile expected, StoredInstructionFile desired)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(desired);
        lock (gate)
        {
            string source = FilePath(expected.Name), target = FilePath(desired.Name);
            string original = File.ReadAllText(source, Utf8);
            var before = Descriptions();
            if (original != expected.Content || before.GetValueOrDefault(Path.GetFileName(source), "") != expected.Description)
                throw new InvalidOperationException("Instruction file changed while this editor was open. Reopen it before saving.");
            bool rename = !source.Equals(target, StringComparison.Ordinal);
            bool caseOnly = rename && HostFileSystem.Comparer.Equals(source, target);
            if (rename && !caseOnly && File.Exists(target)) throw new IOException("Rename target already exists.");
            var after = new Dictionary<string, string>(before, StringComparer.OrdinalIgnoreCase);
            after.Remove(Path.GetFileName(source));
            if (!string.IsNullOrWhiteSpace(desired.Description)) after[Path.GetFileName(target)] = desired.Description;
            bool bodyWritten = false, metadataWritten = false;
            try
            {
                AtomicWrite(source, desired.Content);
                bodyWritten = true;
                WriteDescriptions(after);
                metadataWritten = true;
                if (caseOnly)
                {
                    var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
                    File.Move(source, temp);
                    try { File.Move(temp, target); }
                    catch { File.Move(temp, source); throw; }
                }
                else if (rename) File.Move(source, target, overwrite: false);
            }
            catch (Exception failure)
            {
                try
                {
                    if (bodyWritten) AtomicWrite(source, original);
                    if (metadataWritten) WriteDescriptions(before);
                }
                catch (Exception rollback) { throw new AggregateException("Instruction save and rollback failed.", failure, rollback); }
                throw;
            }
            if (rename) LibraryMoved?.Invoke(Path.GetFileName(source), Path.GetFileName(target));
        }
        CatalogChanged?.Invoke();
    }
}
