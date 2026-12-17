using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Agora.Storage;

// Holds a seekable source open from validation through restoration, preventing source replacement.
public sealed class NativeArchive : IDisposable
{
    private readonly ZipArchive zip;
    private readonly Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.Ordinal);
    public int Version { get; }
    public IReadOnlyList<string> Categories { get; }
    public IReadOnlyList<string> GraphEntries { get; }
    public IReadOnlyList<string> Names => entries.Keys.ToArray();
    public List<string> Warnings { get; } = [];
    public NativeArchive(string path, CancellationToken token = default)
    {
        zip = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), ZipArchiveMode.Read);
        try
        {
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long metadata = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                bool directory = entry.FullName.EndsWith('/');
                string name = directory ? entry.FullName[..^1] : entry.FullName;
                ValidateName(name);
                if (!identities.Add(name)) throw new InvalidDataException("Duplicate archive entry.");
                if (directory) directories.Add(name);
                else { files.Add(name); entries.Add(name, entry); }
                int slash = name.IndexOf('/');
                while (slash >= 0) { directories.Add(name[..slash]); slash = name.IndexOf('/', slash + 1); }
                if (!directory && !IsGraph(name) && !IsResource(name)) metadata = checked(metadata + entry.Length);
                if (metadata > 256L * 1024 * 1024) throw new InvalidDataException("Archive metadata exceeds 256 MiB.");
                ValidateBytes(entry, token);
            }
            if (files.Overlaps(directories)) throw new InvalidDataException("Archive file/directory collision.");
            var manifest = ReadObject("manifest.json");
            Version = manifest.GetProperty("agora_export_version").GetInt32();
            if (Version is < 1 or > 6) throw new InvalidDataException("Unsupported .agora archive version.");
            Categories = manifest.GetProperty("categories").EnumerateArray().Select(value => value.GetString() ??
                throw new InvalidDataException("Invalid archive category.")).ToArray();
            if (Categories.Distinct(StringComparer.Ordinal).Count() != Categories.Count) throw new InvalidDataException("Duplicate archive category.");
            if (!Categories.Contains("conversations")) GraphEntries = [];
            else if (Version < 5)
            {
                Require("conversations.json"); GraphEntries = ["conversations.json"];
            }
            else
            {
                Require("conv/tasks.json");
                var index = ReadObject("conv/index.json");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var graphEntries = new List<string>();
                foreach (var item in index.GetProperty("conversations").EnumerateArray())
                {
                    var id = item.GetProperty("id").GetString()!;
                    string expected = ConversationEntry(id);
                    if (!ids.Add(id) || item.GetProperty("entry").GetString() != expected)
                        throw new InvalidDataException("Duplicate or mismatched conversation index.");
                    Require(expected); graphEntries.Add(expected);
                    using var source = Open(expected);
                    var headers = NativeJsonRecords.Read(source).Where(row => row.Array == "conversations").ToArray();
                    if (headers.Length != 1 || headers[0].Value.GetProperty("id").GetString() != id)
                        throw new InvalidDataException("Conversation item does not match its index.");
                }
                GraphEntries = graphEntries;
            }
            foreach (var category in Categories.Where(value => value is not ("conversations" or "memories" or "settings" or "system_prompts")))
                Warnings.Add(category == "api_keys" ? "API Keys are not imported or exported by desktop." : "Unsupported category: " + category);
        }
        catch { zip.Dispose(); throw; }
    }

    internal long? EntryLength(string name) => entries.TryGetValue(name, out var entry) ? entry.Length : null;
    public Stream Open(string name) => Require(name).Open();
    public JsonElement ReadJson(string name)
    {
        using var stream = Open(name);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 128 });
        return document.RootElement.Clone();
    }
    public string ReadText(string name)
    {
        using var stream = Open(name);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }
    public JsonElement ReadObject(string name)
    {
        var value = ReadJson(name);
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Archive entry must be an object: " + name);
        return value;
    }
    public IEnumerable<(string Array, JsonElement Value)> GraphRecords(CancellationToken token = default)
    {
        foreach (string name in GraphEntries)
        {
            using var stream = Open(name);
            foreach (var record in NativeJsonRecords.Read(stream)) { token.ThrowIfCancellationRequested(); yield return record; }
        }
    }
    public IEnumerable<JsonElement> TaskRecords(CancellationToken token = default)
    {
        if (!Categories.Contains("conversations")) yield break;
        if (Version < 5)
        {
            foreach (var record in GraphRecords(token)) if (record.Array == "tasks") yield return record.Value;
            yield break;
        }
        using var stream = Open("conv/tasks.json");
        foreach (var record in NativeJsonRecords.Read(stream))
        {
            token.ThrowIfCancellationRequested();
            if (record.Array != "tasks") throw new InvalidDataException("Unexpected tasks collection.");
            yield return record.Value;
        }
    }

    public static string ConversationEntry(string id) => "conv/items/" + Convert.ToHexString(Encoding.UTF8.GetBytes(id)).ToLowerInvariant() + ".json";
    public static bool IsResource(string name) => name.StartsWith("media/", StringComparison.Ordinal) ||
        name.StartsWith("images/", StringComparison.Ordinal) || name.StartsWith("videos/", StringComparison.Ordinal) || name == "custom_font/font";
    private static bool IsGraph(string name) => name == "conversations.json" || name == "conv/index.json" ||
        name == "conv/tasks.json" || name.StartsWith("conv/items/", StringComparison.Ordinal);
    public static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains(':') || name.Contains('\0') ||
            name.Split('/').Any(part => part is "" or "." or "..")) throw new InvalidDataException("Unsafe archive path.");
    }
    private ZipArchiveEntry Require(string name) => entries.GetValueOrDefault(name) ?? throw new InvalidDataException("Missing archive entry: " + name);
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint value = (uint)index;
        for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
        return value;
    }).ToArray();
    private static void ValidateBytes(ZipArchiveEntry entry, CancellationToken token)
    {
        using var stream = entry.Open();
        byte[] buffer = new byte[65536];
        long length = 0; uint crc = uint.MaxValue;
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            length = checked(length + read);
            if (length > entry.Length) throw new InvalidDataException("Archive entry exceeds its declared length.");
            for (int i = 0; i < read; i++) crc = CrcTable[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
        }
        if (length != entry.Length || ~crc != entry.Crc32) throw new InvalidDataException("Archive entry size or CRC mismatch.");
    }
    public void Dispose() => zip.Dispose();
}
