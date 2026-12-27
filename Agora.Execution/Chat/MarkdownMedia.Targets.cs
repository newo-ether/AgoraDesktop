using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class MarkdownMedia
{
    private sealed record Target(string Server, string Path);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Decode percent escapes once. '+' stays a plus in a path or device name.
    private static string Decode(string value)
    {
        if (!value.Contains('%')) return value;
        var bytes = StrictUtf8.GetBytes(value);
        int write = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '%') bytes[write++] = bytes[i];
            else
            {
                if (i + 2 >= bytes.Length || !Uri.IsHexDigit((char)bytes[i + 1]) || !Uri.IsHexDigit((char)bytes[i + 2]))
                    throw new FormatException();
                bytes[write++] = (byte)(16 * Uri.FromHex((char)bytes[i + 1]) + Uri.FromHex((char)bytes[i + 2]));
                i += 2;
            }
        }
        return StrictUtf8.GetString(bytes, 0, write);
    }

    private static Target? Parse(string? destination)
    {
        if (string.IsNullOrWhiteSpace(destination)) return null;
        string raw = destination.Trim();
        if (raw.StartsWith('<') && raw.EndsWith('>')) raw = raw[1..^1];
        int cut = raw.AsSpan().IndexOfAny('?', '#');
        string ext = Path.GetExtension(cut < 0 ? raw : raw[..cut]).ToLowerInvariant();
        if (ext is ".mp4" or ".m4v" or ".webm" or ".mov" or ".mkv" or ".avi" or ".3gp" or ".ogv" or
            ".mp3" or ".wav" or ".ogg" or ".oga" or ".opus" or ".m4a" or ".aac" or ".flac" or ".amr") return null;
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return !raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) && Uri.TryCreate(raw, UriKind.Absolute, out var web) &&
                web.Host.Length > 0 ? new Target("", raw) : null;
        if (ext is ".html" or ".htm") return null;
        try
        {
            if (!raw.StartsWith("shell://", StringComparison.OrdinalIgnoreCase))
            {
                // The shared client counts readable Android roots. They consume an
                // ordinal but can only resolve to a previously attached display copy.
                var path = Decode(raw.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile ? uri.AbsolutePath : raw);
                if (raw.Length > 3 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' && raw[2] is '/' or '\\' &&
                    !path.Any(char.IsControl) && !path.Replace('\\','/').Split('/').Contains(".."))
                    return new(LocalShellTools.ServerName.ToUpperInvariant(), path);
                if (Path.IsPathFullyQualified(path) && path.StartsWith('/') && !path.StartsWith("//") &&
                    !path.Any(char.IsControl) && !path.Split('/').Contains(".."))
                    return new(LocalShellTools.ServerName.ToUpperInvariant(), path);
                string[] roots = ["/home/agora/", "/mnt/shared/", "/storage/emulated/0/", "/storage/self/primary/", "/sdcard/"];
                if (path.Contains('\0') || path.Split('/').Contains("..") ||
                    !roots.Any(root => path.Length > root.Length && path.StartsWith(root, StringComparison.Ordinal))) return null;
                return new("LOCAL SANDBOX", path);
            }
            int slash = raw.IndexOf('/', 8);
            if (slash < 9) return null;
            var server = Decode(raw[8..slash]).Trim();
            var file = Decode(raw[(slash + 1)..]);
            if (server.Length == 0 || string.IsNullOrWhiteSpace(file) || file.Contains('\0') || server.Contains('\0')) return null;
            if (!file.StartsWith('/') && (file.Length < 2 || file[1] != ':')) file = "/" + file;
            return new(server.ToUpperInvariant(), file);
        }
        catch (Exception e) when (e is FormatException or ArgumentException) { return null; }
    }

    public static string? ManagedCopy(string root, string link, IEnumerable<StoredMessage> branch) =>
        Parse(link) is { Server.Length: > 0 } image ? FindCopy(root, image, branch) : null;

    private static string? FindCopy(string root, Target image, IEnumerable<StoredMessage> branch)
    {
        string? result = null;
        static string Text(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        static IEnumerable<JsonElement> Items(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(key, out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray() : [];
        static bool Available(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
            (!item.TryGetProperty("unavailable", out var missing) || missing.ValueKind != JsonValueKind.True);

        void Candidate(string file, string? server = null, string? original = null)
        {
            server ??= LocalShellTools.ServerName;
            if (file.Length == 0 || !server.Equals(image.Server, StringComparison.OrdinalIgnoreCase)) return;
            var comparison = server.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase)
                ? ExecutionPlatform.Current.PathComparison : StringComparison.Ordinal;
            if ((original ?? file).Replace('\\', '/').Equals(image.Path.Replace('\\', '/'), comparison) &&
                WebUiService.ValidMediaPath(root, file, out _)) result = file;
        }

        foreach (var row in branch)
        {
            var payload = row.Payload.Element;
            if (row.Role == StoredMessageRole.User)
            {
                foreach (var value in Items(payload, "images"))
                    if (value.ValueKind == JsonValueKind.String) Candidate(value.GetString()!);
                if (Text(payload, "attachmentMeta") is { Length: > 0 } meta)
                {
                    try
                    {
                        using var json = JsonDocument.Parse(meta);
                        foreach (var entry in Items(json.RootElement, "items"))
                            if (Text(entry, "type") == "image" && OpenAiChatContext.IsFileReference(entry))
                                Candidate(Text(entry, "originalUri"));
                    }
                    catch (JsonException) { }
                }
            }
            if (row.Role != StoredMessageRole.Model) continue;
            foreach (var tool in Items(payload, "segments"))
            {
                if (Text(tool, "type") is not ("tool" or "hosted_tool")) continue;
                var images = Items(tool, "toolImages").Where(Available).ToArray();
                foreach (var item in images) Candidate(Text(item, "path"));
                if (Text(tool, "toolName") != "file_view_image" || images.Length != 1) continue;
                try
                {
                    using var json = JsonDocument.Parse(Text(tool, "toolResult"));
                    Candidate(Text(images[0], "path"), Text(json.RootElement, "server"), Text(json.RootElement, "path"));
                }
                catch (JsonException) { }
            }
        }
        return result;
    }
}
