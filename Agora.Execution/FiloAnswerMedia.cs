using Agora.Storage;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Agora.Execution.FiloDownloads;

namespace Agora.Execution;

// A slot is an occurrence in a native answer, not a path supplied by a remote reader.
internal sealed class FiloAnswerMedia(Func<string, bool> enabled)
{
    internal sealed record Asset(int Slot, string Link, string Path, string Name, string Mime, string Reference);

    internal IReadOnlyList<Asset> Project(StoredMessage row)
    {
        if (row.Role != StoredMessageRole.Model ||
            row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped) ||
            row.RunId.StartsWith("peer_", StringComparison.Ordinal) ||
            row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            !row.Payload.Json.Contains("shell://", StringComparison.OrdinalIgnoreCase) ||
            (row.Payload.Element.TryGetProperty("syncHistory", out var history) && history.ValueKind == JsonValueKind.True) ||
            !row.Payload.Element.TryGetProperty("segments", out var segments) ||
            segments.ValueKind != JsonValueKind.Array || !enabled(row.ConversationId)) return [];

        List<string> results = [];
        List<Asset> assets = [];
        int slot = 0;
        foreach (var part in segments.EnumerateArray())
        {
            slot++;
            if (part.ValueKind != JsonValueKind.Object) continue;
            if (Text(part, "type") == "tool" && Text(part, "toolState") == "succeeded" &&
                Text(part, "toolName") is "shell_exec" or "shell_job_get" or "shell_job_wait" or "file_write" &&
                Text(part, "toolTarget") == LocalShellTools.ServerName && Text(part, "toolResult") is { Length: > 0 } result)
            {
                results.AddRange(OutputLines(result));
                continue;
            }
            if (results.Count == 0 || Text(part, "type") != "answer" || Text(part, "content") is not { } source ||
                !source.Contains("shell://", StringComparison.OrdinalIgnoreCase)) continue;
            var links = Markdig.Markdown.Parse(source).Descendants<LinkInline>()
                .Where(link => link.Url != null)
                .Select(link => link.Url!).Distinct(StringComparer.Ordinal).Take(64);
            foreach (var link in links)
            {
                if (TryResolve(row, slot, link, results) is { } asset) assets.Add(asset);
                if (assets.Count == 16) return assets;
            }
        }
        return assets;
    }

    private static Asset? TryResolve(StoredMessage row, int slot, string link, List<string> evidence)
    {
        if (link.Length > 4096 || !link.StartsWith("shell://", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var raw = Uri.UnescapeDataString(link[8..]);
            var prefix = LocalShellTools.ServerName + "/";
            if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || raw.Any(char.IsControl) ||
                raw.IndexOfAny(['?', '#']) >= 0) return null;
            var path = LocalShellTools.FromLink(raw[prefix.Length..]).Replace('\\', '/');
            if (path.Length < 4 || !Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
                path.Split('/').Any(part => part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) ||
                path.AsSpan(2).Contains(':')) return null;
            string name = Path.GetFileName(path);
            if (name.Length is < 1 or > 240) return null;
            var mime = FileMime(name);
            if (!mime.StartsWith("audio/", StringComparison.Ordinal) && !mime.StartsWith("video/", StringComparison.Ordinal)) return null;
            if (!evidence.Any(result => ContainsOutput(result, path))) return null;
            if (OperatingSystem.IsWindows() && new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable)) return null;
            var file = new FileInfo(path);
            for (var directory = file.Directory; directory != null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0 ||
                file.Length is <= 0 or > 128 * 1024 * 1024) return null;
            var stamp = $"{row.ConversationId}\0{row.RunId}\0{row.Id}\0{slot}\0{link}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}";
            return new(slot, link, file.FullName, name, mime,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static IEnumerable<string> OutputLines(string result)
    {
        // Decode JSON escapes before separating path components. Preserve plain stdout too.
        if (result.TrimStart().StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(result);
                return json.RootElement.EnumerateObject()
                    .Where(p => p.Value.ValueKind == JsonValueKind.String)
                    .Select(p => p.Value.GetString()!.Replace('\\', '/')).ToArray();
            }
            catch (JsonException) { return [result.Replace(@"\\", "/").Replace('\\', '/')]; }
        }
        return [result.Replace(@"\\", "/").Replace('\\', '/')];
    }

    private static bool ContainsOutput(string result, string path)
    {
        if (HasPath(result, path, ExecutionPlatform.Current.PathComparison)) return true;
        // Local Windows shell commands may report the same file through WSL.
        return OperatingSystem.IsWindows() && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            HasPath(result, $"/mnt/{char.ToLowerInvariant(path[0])}{path[2..]}", StringComparison.Ordinal);
    }

    private static bool HasPath(string source, string token, StringComparison comparison)
    {
        static bool Boundary(char c) => char.IsWhiteSpace(c) || "\"'()[]{}:,;=<>|".Contains(c);
        for (int start = 0; start < source.Length;)
        {
            int pos = source.IndexOf(token, start, comparison);
            if (pos < 0) break;
            int end = pos + token.Length;
            if ((pos == 0 || Boundary(source[pos - 1])) && (end == source.Length || Boundary(source[end]))) return true;
            start = pos + 1;
        }
        return false;
    }

    internal Stream Open(StoredMessage row, string reference)
    {
        var asset = Project(row).SingleOrDefault(item => item.Reference == reference) ?? throw new InvalidDataException();
        var stream = new FileStream(asset.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        try
        {
            Span<byte> header = stackalloc byte[12];
            stream.ReadExactly(header);
            if (!Matches(header, asset.Mime) || !Project(row).Contains(asset)) throw new InvalidDataException();
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static bool Matches(ReadOnlySpan<byte> bytes, string mime) => mime switch
    {
        "audio/wav" => bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WAVE"u8),
        "audio/mpeg" => bytes.StartsWith("ID3"u8) || bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0,
        "audio/flac" => bytes.StartsWith("fLaC"u8),
        "audio/ogg" => bytes.StartsWith("OggS"u8),
        "video/webm" => bytes.StartsWith((ReadOnlySpan<byte>)[0x1a, 0x45, 0xdf, 0xa3]),
        "video/mp4" or "audio/mp4" or "video/quicktime" => bytes[4..].StartsWith("ftyp"u8),
        _ => false,
    };
}
