using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Entry(string Name, string Mime, string Reference, string? FilePath, string? Body);
    private sealed class HistoryMedia
    {
        public List<string> Names { get; } = [];
        public List<Entry> Images { get; } = [];
        public List<Entry> Downloads { get; } = [];
    }

    private static string FileMime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".wav" => "audio/wav", ".ogg" => "audio/ogg",
        ".flac" => "audio/flac", ".html" => "text/html", ".pdf" => "application/pdf",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".csv" => "text/csv", ".zip" => "application/zip",
        ".txt" or ".md" or ".log" or ".json" => "text/plain", _ => "application/octet-stream"
    };

    // A reference identifies a visible occurrence. Local paths and embedded
    // text stay in this process, including when the phone requests history.
    private HistoryMedia HistoryFiles(StoredMessage row)
    {
        var result = new HistoryMedia();
        if (row.Role != StoredMessageRole.User) return result;
        var media = Path.Combine(runtime.Paths.Root, "media");
        var payload = row.Payload.Element;
        var images = payload.TryGetProperty("images", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Take(512).ToArray() : [];
        var claimed = new HashSet<int>();
        string? Image(int i) => i >= 0 && i < images.Length && images[i].ValueKind == JsonValueKind.String
            ? images[i].GetString() : null;

        void Add(string? label, string? file, string? body, bool image)
        {
            if (result.Names.Count + result.Downloads.Count >= 16) return;
            var name = Path.GetFileName(label?.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name.Any(char.IsControl) || name.Contains(':'))
                name = image ? "image" : "attachment";
            string stamp;
            if (file != null && SqliteConversationStore.IsManagedAttachment(file, media))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length is <= 0 or > 128 * 1024 * 1024 ||
                        image && !WebUiService.ValidMediaPath(runtime.Paths.Root, file, out _)) return;
                    stamp = $"{file}\n{info.Length}\n{info.LastWriteTimeUtc.Ticks}";
                    body = null;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            }
            else if (!image && body is { Length: > 0 and <= 500_000 })
            {
                file = null;
                stamp = body;
            }
            else
            {
                result.Names.Add(name);
                return;
            }

            int index = result.Names.Count + result.Downloads.Count;
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{row.Id}\0{index}\0{name}\0{stamp}")));
            if (image)
            {
                result.Images.Add(new(name, "", $"attachment:{result.Names.Count}:{fingerprint}", file, null));
                result.Names.Add(name);
            }
            else result.Downloads.Add(new(name, body == null ? FileMime(name) : "text/plain", fingerprint, file, body));
        }

        foreach (var item in WebBrowserSession.AttachmentMetadata(row))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = Text(item, "type");
            int slot = item.TryGetProperty("image_index", out var raw) && raw.ValueKind == JsonValueKind.Number &&
                raw.TryGetInt32(out int value) && value >= 0 && value < images.Length ? value : -1;
            if (slot >= 0)
            {
                int count = item.TryGetProperty("page_count", out var pages) && pages.ValueKind == JsonValueKind.Number &&
                    pages.TryGetInt32(out int n) ? Math.Clamp(n, 1, images.Length - slot) : 1;
                for (int i = slot; i < slot + count; i++) claimed.Add(i);
            }
            var unavailable = item.TryGetProperty("unavailable", out var missing) && missing.ValueKind == JsonValueKind.True;
            var original = !unavailable && Text(item, "storage") == "app_private" ? Text(item, "originalUri") : null;
            var image = type == "image";
            var file = image && !unavailable ? Image(slot) ?? original : original;
            Add(Text(item, "file_name"), file, !unavailable && type == "file" ? Text(item, "text_content") : null, image);
        }
        for (int i = 0; i < images.Length; i++)
            if (!claimed.Contains(i) && Image(i) is { } path) Add(Path.GetFileName(path), path, null, true);
        return result;
    }

    internal Stream OpenAttachment(JsonElement command)
    {
        var id = Text(command, "id") ?? throw new InvalidDataException();
        var message = Text(command, "messageId");
        var reference = Text(command, "reference");
        if (!runtime.ReadChatCatalog().Any(c => c.Id == id) || runtime.Store.ReadSnapshot(id) is not { } graph)
            throw new InvalidDataException();
        var row = DesktopRuntime.SelectedMessages(graph).FirstOrDefault(m => m.Id == message && DesktopRuntime.IsVisibleMessage(m))
            ?? throw new InvalidDataException();
        var files = HistoryFiles(DesktopRuntime.ResolveDisplayMessage(graph, row));
        var entry = files.Downloads.Concat(files.Images).SingleOrDefault(f => f.Reference == reference)
            ?? throw new InvalidDataException();
        if (entry.Body != null) return new MemoryStream(Encoding.UTF8.GetBytes(entry.Body), false);
        return new FileStream(entry.FilePath!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
    }
}
