using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Agora.Storage;

// Transport touches only declared attachment references, never arbitrary paths from imported JSON.
internal sealed class NativeArchiveMedia : IDisposable
{
    private readonly string root;
    private readonly NativeArchive? source;
    private readonly ZipArchive? destination;
    private readonly CancellationToken token;
    private readonly Dictionary<string, string> mapped = new(StringComparer.Ordinal);
    private readonly string importDirectory;
    private bool published;
    public HashSet<string> Referenced { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];

    public NativeArchiveMedia(string root, CancellationToken token, NativeArchive? source = null, ZipArchive? destination = null)
    {
        this.root = Path.GetFullPath(root); this.token = token; this.source = source; this.destination = destination;
        importDirectory = Path.Combine(this.root, (source is null && destination is null ? "fork-" : "import-") + Guid.NewGuid().ToString("N"));
    }
    public void Publish() => published = true;
    public JsonObject Rewrite(JsonObject row)
    {
        token.ThrowIfCancellationRequested();
        if (row["images"] is JsonArray images) RewriteMessageImages(row, images);
        else if (row["attachmentMeta"] is not null) RewriteMessageImages(row, new JsonArray());
        RewriteSegments(row["segments"] as JsonArray);
        if (row["toolCallJson"] is JsonValue call && call.TryGetValue<string>(out var rawCall) && !string.IsNullOrWhiteSpace(rawCall))
        {
            var parsed = JsonNode.Parse(rawCall);
            RewriteSegments(parsed as JsonArray);
            row["toolCallJson"] = parsed?.ToJsonString();
        }
        if (row["draftAttachments"] is JsonValue draft && draft.TryGetValue<string>(out var rawDraft) && !string.IsNullOrWhiteSpace(rawDraft))
        {
            var parsed = JsonNode.Parse(rawDraft) as JsonArray ?? throw new InvalidDataException("Malformed draft attachments.");
            RewriteDrafts(parsed); row["draftAttachments"] = parsed.ToJsonString();
        }
        if (row["agoraDesktopPayload"] is JsonObject original) Rewrite(original);
        return row;
    }

    private void RewriteMessageImages(JsonObject row, JsonArray images)
    {
        string id = Text(row, "id") ?? "";
        var retained = new JsonArray();
        var indices = new Dictionary<int, int>();
        var originals = images.Select(value => value?.GetValue<string>() ?? "").ToArray();
        JsonObject meta = row["attachmentMeta"] is JsonValue value && value.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? JsonNode.Parse(raw) as JsonObject ?? throw new InvalidDataException("Malformed attachment metadata.") : new JsonObject();
        var items = meta["items"] as JsonArray ?? new JsonArray();
        var claimed = new HashSet<int>();
        var excluded = new HashSet<int>();
        foreach (var item in items.OfType<JsonObject>())
            if (item["image_index"]?.GetValue<int>() is { } start)
                for (int i = 0; i < originals.Length; i++)
                    if (i >= start && (long)i - start < Math.Max(1, item["page_count"]?.GetValue<int>() ?? 1))
                    {
                        claimed.Add(i);
                        if (item["unavailable"]?.GetValue<bool>() == true || Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime") excluded.Add(i);
                    }
        for (int index = 0; index < originals.Length; index++)
        {
            if (excluded.Contains(index)) continue;
            string entry = source?.Version < 4 ? "images/" + id + "/" + index : originals[index];
            if (Map(entry, "images") is not { } path) continue;
            indices.Add(index, retained.Count); retained.Add(path);
        }
        row["images"] = retained;
        for (int i = 0; i < originals.Length; i++)
            if (!claimed.Contains(i)) items.Add(new JsonObject { ["type"] = "image", ["image_index"] = i, ["file_name"] = FileName(originals[i]) });
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not JsonObject item) throw new InvalidDataException("Malformed attachment item.");
            if (Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime") { items.RemoveAt(i); continue; }
            string? original = Text(item, "originalUri");
            item["file_name"] ??= FileName(original);
            string type = Text(item, "type") ?? throw new InvalidDataException("Attachment type is missing.");
            bool unavailable = item["unavailable"]?.GetValue<bool>() == true;
            int? old = item["image_index"]?.GetValue<int>();
            int count = Math.Max(1, item["page_count"]?.GetValue<int>() ?? 1);
            var surviving = old is null ? [] : indices.Where(pair => pair.Key >= old.Value && (long)pair.Key - old.Value < count).OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
            bool linked = old is null && item["text_content"] is null && original is not null &&
                Text(item, "storage") == "app_private" && type is "file" or "image" or "video" or "pdf";
            string? local = unavailable ? null : linked ? Map(original, "files") :
                type == "video" ? Map(source?.Version < 4 ? "videos/" + id + "/" + (old ?? 0) : original, "videos") : null;
            unavailable |= linked ? local is null : type switch { "image" or "pdf" => surviving.Length == 0, "video" => local is null, "file" => item["text_content"] is null, _ => false };
            item["originalUri"] = local; item["storage"] = "app_private"; item["sandbox_path"] = null; item["unavailable"] = unavailable;
            item["image_index"] = unavailable || old is null ? null : surviving.FirstOrDefault();
            if (item["page_count"] is not null) item["page_count"] = unavailable ? null : surviving.Length;
            if (unavailable) { item["text_content"] = null; Missing(); }
        }
        if (items.Count != 0 || row["attachmentMeta"] is not null)
        { meta["items"] = items; row["attachmentMeta"] = meta.ToJsonString(); }
    }

    private void RewriteDrafts(JsonArray drafts)
    {
        for (int i = drafts.Count - 1; i >= 0; i--)
        {
            if (drafts[i] is not JsonObject item) throw new InvalidDataException("Malformed draft attachment.");
            if (Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime") { drafts.RemoveAt(i); continue; }
            string? local = Text(item, "localPath"), uri = Text(item, "uri");
            item["fileName"] ??= FileName(local ?? uri);
            string? path = item["unavailable"]?.GetValue<bool>() == true ? null : Map(local, "drafts") ?? Map(uri, "drafts");
            item["localPath"] = path; item["uri"] = path ?? ""; item["unavailable"] = path is null;
            item["storage"] = "app_private"; item["sandboxPath"] = null;
            foreach (string key in new[] { "processedFrames", "preRenderedPaths" })
            {
                var old = item[key] as JsonArray;
                item[key] = path is null || old is null ? null : new JsonArray(old.Select(value => Map(value?.GetValue<string>(), "images"))
                    .Where(value => value is not null).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            }
            if (path is null) { item["selectedPages"] = null; Missing(); }
        }
    }
    private void RewriteSegments(JsonArray? segments)
    {
        if (segments is null) return;
        foreach (var segment in segments.OfType<JsonObject>())
            if (segment["toolImages"] is JsonArray images)
                for (int i = images.Count - 1; i >= 0; i--)
                {
                    if (images[i] is not JsonObject image || Map(Text(image, "path"), "images") is not { } path) { images.RemoveAt(i); Missing(); }
                    else image["path"] = path;
                }
    }
    private string? Map(string? name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (mapped.TryGetValue(name, out var previous)) { if (destination is not null) Referenced.Add(previous); return previous; }
        token.ThrowIfCancellationRequested();
        if (source is not null)
        {
            if (!ConversationResource(name) || source.EntryLength(name) is not { } length) return null;
            CheckLinks(root); Directory.CreateDirectory(importDirectory);
            if (new DriveInfo(Path.GetPathRoot(importDirectory)!).AvailableFreeSpace < length)
                throw new IOException("Insufficient space for archive media.");
            string path = Path.Combine(importDirectory, Guid.NewGuid().ToString("N") + Extension(name));
            try
            {
                using var input = source.Open(name);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                Copy(input, output, path); output.Flush(flushToDisk: true);
                mapped.Add(name, path); return path;
            }
            catch { if (File.Exists(path)) File.Delete(path); throw; }
        }
        string full;
        try { full = Path.GetFullPath(name); } catch (ArgumentException) { return null; }
        if (!Path.IsPathFullyQualified(name) || !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
        CheckLinks(full);
        if (destination is null)
        {
            CheckLinks(root); Directory.CreateDirectory(importDirectory);
            string clone = Path.Combine(importDirectory, Guid.NewGuid().ToString("N") + Extension(full));
            using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(clone, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { Copy(input, output, clone); output.Flush(flushToDisk: true); }
            mapped.Add(name, clone); return clone;
        }
        string entry = "media/" + kind + "/" + Guid.NewGuid().ToString("N") + Extension(full);
        using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = destination!.CreateEntry(entry, CompressionLevel.Optimal).Open()) Copy(input, output, null);
        mapped.Add(name, entry); Referenced.Add(entry); return entry;
    }
    private void Copy(Stream input, Stream output, string? target)
    {
        byte[] buffer = new byte[65536]; int count;
        while ((count = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (target is not null && new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < count)
                throw new IOException("Insufficient space for archive media.");
            output.Write(buffer, 0, count);
        }
    }
    private void Missing()
    {
        const string warning = "Unavailable attachment resources were retained as typed placeholders; foreign device paths were not opened.";
        if (!Warnings.Contains(warning, StringComparer.Ordinal)) Warnings.Add(warning);
    }
    private static string? Text(JsonObject item, string key) => item[key]?.GetValue<string>();
    private static string? FileName(string? value) => value?.Split('?', '#')[0].TrimEnd('/', '\\').Split('/', '\\').LastOrDefault();
    private static string Extension(string name)
    {
        string extension = Path.GetExtension(name);
        return extension.Length is >= 2 and <= 11 && extension[1..].All(char.IsAsciiLetterOrDigit) ? extension.ToLowerInvariant() : ".bin";
    }
    private static bool ConversationResource(string name) => name.StartsWith("media/", StringComparison.Ordinal) ||
        name.StartsWith("images/", StringComparison.Ordinal) || name.StartsWith("videos/", StringComparison.Ordinal);
    private static void CheckLinks(string path)
    {
        for (FileSystemInfo? entry = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path); entry is not null;
            entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Archive media cannot traverse links.");
    }
    public void Dispose()
    {
        if ((source is not null || destination is null) && !published && Directory.Exists(importDirectory)) Directory.Delete(importDirectory, recursive: true);
    }
}
