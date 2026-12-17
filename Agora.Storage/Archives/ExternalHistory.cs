using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Storage;

// Convert only history into a private native staging file, never extract arbitrary paths.
// NativeArchive then validates the graph and uses its ordinary idle/merge transaction.
public sealed class ExternalHistory : IDisposable
{
    public string Path { get; }
    public int Conversations { get; private set; }
    public int Messages { get; private set; }
    public int Skipped { get; private set; }
    private const long Limit = 512L * 1024 * 1024;

    private ExternalHistory(string folder)
    {
        Directory.CreateDirectory(folder);
        Path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".agora");
    }

    public static async Task<ExternalHistory> PrepareAsync(string source, bool claude, string folder, CancellationToken token = default)
    {
        var result = new ExternalHistory(folder);
        try
        {
            await result.ConvertAsync(source, claude, token).ConfigureAwait(false);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private async Task ConvertAsync(string source, bool claude, CancellationToken token)
    {
        using var output = ZipFile.Open(Path, ZipArchiveMode.Create);
        void Write(string path, object record)
        {
            using var stream = output.CreateEntry(path, CompressionLevel.Fastest).Open();
            JsonSerializer.Serialize(stream, record);
        }
        var index = new List<object>();
        var seen = new HashSet<string>();
        async Task ReadAsync(Stream stream)
        {
            await foreach (var chat in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                string? key = claude ? Text(chat, "uuid") : Text(chat, "conversation_id") ?? Text(chat, "id");
                string id = (claude ? "claude-" : "chatgpt-") + Hash(key ?? chat.GetRawText());
                if (!seen.Add(id)) { Skipped++; continue; }
                var rows = Parse(chat, id, claude, token);
                if (rows.Count == 0) { Skipped++; continue; }
                var title = Text(chat, claude ? "name" : "title") ?? "";
                var updated = Time(chat, claude ? "updated_at" : "update_time") ?? rows.Max(m => m.timestamp);
                var entry = NativeArchive.ConversationEntry(id);
                Write(entry, new { conversations = new[] { new { id, title, lastUpdated = updated } }, messages = rows });
                index.Add(new { id, entry });
                Conversations++; Messages += rows.Count;
            }
        }
        using var input = File.OpenRead(source);
        if (input.ReadByte() < 0) throw new InvalidDataException("Empty history file.");
        input.Position = 0;
        if (System.IO.Path.GetExtension(source).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (input.Length > Limit) throw new InvalidDataException("History exceeds 512 MiB.");
            await ReadAsync(input).ConfigureAwait(false);
        }
        else
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            long left = Limit;
            foreach (var entry in zip.Entries.Where(e => Regex.IsMatch(e.Name, @"^conversations(?:-\d+)?\.json$",
                         RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                if (entry.Length > left) throw new InvalidDataException("History exceeds 512 MiB.");
                left -= entry.Length;
                using var stream = entry.Open();
                await ReadAsync(stream).ConfigureAwait(false);
            }
        }
        if (Conversations == 0) throw new InvalidDataException("This file contains no importable data.");
        Write("manifest.json", new { agora_export_version = 6, categories = new[] { "conversations" } });
        Write("conv/index.json", new { conversations = index });
        Write("conv/tasks.json", new { tasks = Array.Empty<object>() });
    }

    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    private static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Time(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds) && seconds is >= 0 and < 253402300800)
            return (long)(seconds * 1000);
        return DateTimeOffset.TryParse(Text(obj, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when.ToUnixTimeMilliseconds() : null;
    }

    private sealed record Row(string id, string conversationId, string? parentId, string participant, string text,
        long timestamp, string? modelName, string? thoughts);
    private List<Row> Parse(JsonElement chat, string id, bool claude, CancellationToken token)
    {
        var parents = new Dictionary<string, string?>();
        var accepted = new Dictionary<string, Row>();
        long fallback = Time(chat, claude ? "created_at" : "create_time") ?? 0;
        if (claude)
        {
            string? previous = null;
            foreach (var item in Items(chat, "chat_messages"))
            {
                token.ThrowIfCancellationRequested();
                string key = Text(item, "uuid") ?? throw new InvalidDataException("Missing Claude message ID.");
                parents.Add(key, Field(item, "parent_message_uuid").ValueKind == JsonValueKind.Undefined
                    ? previous : Text(item, "parent_message_uuid"));
                previous = key;
                string? sender = Text(item, "sender");
                if (sender is not ("human" or "assistant")) continue;
                var parts = Items(item, "content").ToArray();
                var text = string.Join("\n", parts.Where(p => Text(p, "type") == "text").Select(p => Text(p, "text")));
                if (string.IsNullOrWhiteSpace(text)) text = Text(item, "text") ?? "";
                foreach (var file in Items(item, "attachments"))
                {
                    var extracted = Text(file, "extracted_content");
                    if (extracted is null) { Skipped++; continue; }
                    text += "\n\n" + Text(file, "file_name") + "\n" + extracted;
                }
                Skipped += Items(item, "files").Count();
                var thought = string.Join("\n", parts.Select(p => Text(p, "thinking")).Where(v => !string.IsNullOrEmpty(v)));
                if (text.Length == 0 && thought.Length == 0) { Skipped++; continue; }
                accepted.Add(key, new(Hash(id + key), id, null, sender == "human" ? "USER" : "MODEL", text,
                    Time(item, "created_at") ?? fallback++, "Claude", thought.Length > 0 ? thought : null));
            }
        }
        else if (Field(chat, "mapping") is { ValueKind: JsonValueKind.Object } mapping)
        {
            foreach (var node in mapping.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                parents.Add(node.Name, Text(node.Value, "parent"));
                var item = Field(node.Value, "message");
                string? role = Text(Field(item, "author"), "role");
                var meta = Field(item, "metadata");
                if (role is not ("user" or "assistant") || Field(meta, "is_visually_hidden_from_conversation").ValueKind == JsonValueKind.True) continue;
                var content = Field(item, "content");
                var parts = Items(content, "parts").ToArray();
                Skipped += parts.Count(p => p.ValueKind != JsonValueKind.String && Text(p, "text") is null);
                var text = string.Join("\n", parts.Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : Text(p, "text"))
                    .Where(s => !string.IsNullOrEmpty(s)));
                if (string.IsNullOrWhiteSpace(text)) text = Text(content, "text") ?? Text(content, "result") ?? "";
                if (text.Length == 0) { Skipped++; continue; }
                accepted.Add(node.Name, new(Hash(id + node.Name), id, null, role == "user" ? "USER" : "MODEL", text,
                    Time(item, "create_time") ?? fallback++, Text(meta, "model_slug") ?? "ChatGPT", null));
            }
        }
        var rows = new List<Row>();
        foreach (var (key, row) in accepted)
        {
            string? parent = parents[key];
            var seen = new HashSet<string> { key };
            while (parent != null && parents.ContainsKey(parent) && !accepted.ContainsKey(parent))
            {
                if (!seen.Add(parent)) throw new InvalidDataException("Cyclic history.");
                parent = parents[parent];
            }
            rows.Add(row with { parentId = parent != null && accepted.TryGetValue(parent, out var match) ? match.id : null });
        }
        return rows;
    }

    public void Dispose() => File.Delete(Path);
}
