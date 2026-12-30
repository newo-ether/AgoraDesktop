using SkiaSharp;
using System.Text;
using System.Text.RegularExpressions;
using Agora.Execution.Sync;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public MarkdownMedia MarkdownMedia { get; }

    // The normal tool reader also accepts local paths. Markdown may only read a
    // named, enabled Conch target after the conversation's shell gate succeeds.
    internal async Task<byte[]> ReadConchPictureAsync(string id, string server, string path, CancellationToken token)
    {
        var target = SelectTarget(Targets(), server, true);
        if (target.Client is null) throw new InvalidDataException();
        CheckShellTarget(id, target, token);
        var bytes = await LoadShellImageAsync(target, path, token).ConfigureAwait(false);
        CheckShellTarget(id, target, token);
        return bytes;
    }
}

// A durable display-only sidecar shared by the native renderer and the authenticated WebUI.
// Individual reads outlive virtualized rows and re-parses, but never the runtime.
public sealed class MarkdownMedia : IAsyncDisposable
{
    private readonly DesktopRuntime runtime;
    private readonly HttpClient network;
    private readonly SemaphoreSlim permits = new(4);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, Task<string?>> pending = new(StringComparer.Ordinal);
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePreciseSourceLocation().UsePipeTables().UseEmphasisExtras().UseAutoLinks().UseTaskLists().Build();
    internal Sync.AnswerTransfers? Transfers { get; set; }
    private readonly ConditionalWeakTable<string, Lazy<Occurrence[]>> normal = new(), dollar = new();
    private sealed record Occurrence(int Start, Target Image, string Link);

    internal MarkdownMedia(DesktopRuntime runtime, HttpMessageHandler? handler = null)
    {
        this.runtime = runtime;
        network = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseCookies = false, UseProxy = false, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = WebTransport.ConnectPublicAsync
        });
    }

    public static bool IsImage(string? destination) => Parse(destination) != null;

    // Native passes its current document while a streaming checkpoint may still be
    // pending. HTTP callers can only supply identifiers and a candidate destination.
    public async Task<string?> LoadAsync(string conversationId, string messageId, string document, int start,
        int ordinal, string destination, CancellationToken token = default, string? source = null, StoredMessage[]? branch = null)
    {
        if (start < 0 || ordinal < 0 || Parse(destination) is not { } requested) return null;
        try
        {
            return await Task.Run(async () =>
            {
                if (lifetime.IsCancellationRequested) return null;
                if (source == null)
                {
                    if (runtime.Store.ReadSnapshot(conversationId) is not { } graph) return null;
                    branch = DesktopRuntime.SelectedMessages(graph).ToArray();
                    var row = branch.FirstOrDefault(r => r.Id == messageId);
                    if (row?.Role != StoredMessageRole.Model || !DesktopRuntime.IsVisibleMessage(row)) return null;
                    source = Document(DesktopRuntime.ResolveDisplayMessage(graph, row), document);
                }
                if (source == null || start > source.Length) return null;
                bool parseDollar = runtime.ReadAppearanceOptions().ParseInlineDollarMath;
                var occurrences = (parseDollar ? dollar : normal).GetValue(source,
                    value => new Lazy<Occurrence[]>(() => ParseImages(value, parseDollar))).Value;
                int first = Array.FindIndex(occurrences, item => item.Start >= start);
                if (first < 0 || ordinal >= occurrences.Length - first) return null;
                int index = first + ordinal;
                var image = occurrences[index].Image;
                if (image != requested) return null;

                var key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { conversationId, messageId, document, index, image })));
                Task<string?> current;
                lock (pending)
                {
                    if (lifetime.IsCancellationRequested) return null;
                    if (pending.TryGetValue(key, out var existing)) current = existing;
                    else
                    {
                        // No file or device I/O while holding the registry lock.
                        current = Task.Run(async () =>
                        {
                            var files = document == "answer" ? Transfers : null;
                            if (files != null && !File.Exists(Path.Combine(runtime.Paths.Root, "markdown-media", key + ".json")) &&
                                await files.Pull(messageId, destination, 1, index, lifetime.Token) is { } received)
                                return received;
                            var path = await ResolveAsync(key, conversationId, messageId, image, branch, lifetime.Token);
                            if (path != null) files?.Publish(messageId, destination, 1, index, path);
                            if (path == null && files != null)
                                return await files.Pull(messageId, destination, 1, index, lifetime.Token, fallback: true);
                            return path;
                        });
                        pending.Add(key, current);
                        _ = current.ContinueWith(_ => { lock (pending) pending.Remove(key); },
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
                return await current.WaitAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or JsonException
            or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static string? Document(StoredMessage row, string document)
    {
        var merged = MessagePresentation.ProjectedSegments(row, out var answer);
        if (document == "answer")
            return answer.Length != 0 ? answer : string.Concat(merged.Where(s => MessagePresentation.Type(s) == "answer")
                .Select(MessagePresentation.Content));
        if (!document.StartsWith("segment:", StringComparison.Ordinal) ||
            !int.TryParse(document.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            document != "segment:" + index.ToString(CultureInfo.InvariantCulture)) return null;
        foreach (var segment in merged)
        {
            string type = MessagePresentation.Type(segment);
            if (type is "answer" or "error") continue;
            if (index-- == 0) return type == "thought" ? MessagePresentation.Content(segment) : null;
        }
        return null;
    }

    private static Occurrence[] ParseImages(string text, bool parseDollar)
    {
        if (!text.Contains("![")) return [];
        var mapped = text.ToWebText(parseDollar);
        var result = new List<Occurrence>();
        int cursor = 0, delta = 0;
        foreach (var image in Markdig.Markdown.Parse(mapped.Markdown, Pipeline).Descendants<LinkInline>())
        {
            string? link = image.GetDynamicUrl?.Invoke() ?? image.Url;
            if (!image.IsImage || Parse(link) is not { } destination) continue;
            while (cursor < mapped.SourceMap.Length && mapped.SourceMap[cursor][0] <= image.Span.Start)
            {
                var point = mapped.SourceMap[cursor++];
                delta = point[1] - point[0];
            }
            result.Add(new Occurrence(image.Span.Start + delta, destination, link!));
        }
        return result.ToArray();
    }

    // Historical display receipts are local. Look up the requested message only,
    // and never initiate a network or filesystem read from a peer-supplied URL.
    internal static bool OfferedOccurrence(StoredMessage owner, string home, string slot, int kind, out string? existing)
    {
        existing = null;
        var source = Document(owner, "answer");
        if (string.IsNullOrEmpty(source)) return false;
        if (kind != Sync.AnswerTransfers.Picture)
        {
            var parsed = Markdown.Parse(source, Pipeline);
            bool Match(string? link) => IsVideo(link) && Sync.AnswerTransfers.Slot(kind, 0, link!) == slot;
            return parsed.Descendants<LinkInline>().Any(i => Match(i.Url)) ||
                parsed.Descendants<LeafBlock>().Any(b => b is ParagraphBlock or HtmlBlock &&
                    Match(VideoBlock(source[b.Span.Start..(b.Span.End + 1)])));
        }
        var images = ParseImages(source, false);
        for (int index = 0; index < images.Length; index++)
        {
            if (Sync.AnswerTransfers.Slot(kind, index, images[index].Link) != slot) continue;
            var conversationId = owner.ConversationId;
            var messageId = owner.Id;
            var image = images[index].Image;
            var key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { conversationId, messageId, document = "answer", index, image })));
            string root = Path.Combine(home, "markdown-media");
            existing = Reopen(root, key, Path.Combine(root, key + ".json"));
            return true;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        Task[] reads;
        lock (pending) reads = pending.Values.ToArray();
        try { await Task.WhenAll(reads).ConfigureAwait(false); }
        finally { network.Dispose(); permits.Dispose(); lifetime.Dispose(); }
    }

    private const int MaxBytes = 20 * 1024 * 1024;
    private sealed record Receipt(string Extension, string Sha256, int Length);

    private async Task<string?> ResolveAsync(string key, string conversationId, string messageId, Target image,
        StoredMessage[]? branch, CancellationToken lifetimeToken)
    {
        try
        {
            await permits.WaitAsync(lifetimeToken).ConfigureAwait(false);
            try
            {
                string root = Path.Combine(runtime.Paths.Root, "markdown-media");
                Directory.CreateDirectory(root);
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return null;
                string receipt = Path.Combine(root, key + ".json");
                // A receipt is authoritative even when its artifact is lost or corrupt.
                if (File.Exists(receipt)) return Reopen(root, key, receipt);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var token = timeout.Token;
                var bytes = image.Server.Length == 0
                    ? await DownloadAsync(image.Path, token).ConfigureAwait(false)
                    : await DeviceAsync(conversationId, messageId, image, branch, token).ConfigureAwait(false);
                if (bytes is not { Length: > 0 and <= MaxBytes } || RasterExtension(bytes) is not { } extension) return null;
                string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                string file = Path.Combine(root, key + "-" + hash + extension);
                await CommitAsync(file, bytes, token).ConfigureAwait(false);
                var metadata = JsonSerializer.SerializeToUtf8Bytes(new Receipt(extension, hash, bytes.Length));
                await CommitAsync(receipt, metadata, token).ConfigureAwait(false);
                return Reopen(root, key, receipt);
            }
            finally { permits.Release(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or HttpRequestException or TimeoutException or
            OperationCanceledException or FormatException or JsonException or KeyNotFoundException or
            NotSupportedException or OverflowException or CryptographicException)
        {
            // Broken images are display failures only. Never reveal URLs or device details.
            return null;
        }
    }

    private static async Task CommitAsync(string target, byte[] bytes, CancellationToken token)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try { File.Move(temp, target); }
            catch (IOException) when (File.Exists(target)) { /* An earlier read won. */ }
        }
        finally { File.Delete(temp); }
    }

    private static string? Reopen(string root, string key, string receipt)
    {
        if (!SqliteConversationStore.IsManagedAttachment(receipt, root) || new FileInfo(receipt).Length > 1024) return null;
        var info = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt));
        if (info is not { Length: > 0 and <= MaxBytes, Sha256.Length: 64 } ||
            info.Sha256.Any(c => !char.IsAsciiHexDigitLower(c)) ||
            info.Extension is not (".png" or ".jpg" or ".gif" or ".webp" or ".bmp")) return null;
        string file = Path.Combine(root, key + "-" + info.Sha256 + info.Extension);
        return SqliteConversationStore.IsManagedAttachment(file, root) && new FileInfo(file).Length == info.Length
            ? file : null;
    }

    private static string? RasterExtension(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes, false));
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 32_000_000) return null;
        string? extension = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => ".jpg", SKEncodedImageFormat.Png => ".png",
            SKEncodedImageFormat.Gif => ".gif", SKEncodedImageFormat.Webp => ".webp",
            SKEncodedImageFormat.Bmp => ".bmp", _ => null
        };
        if (extension == null) return null;
        using var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height);
        return codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success ? extension : null;
    }

    private async Task<byte[]?> DeviceAsync(string conversationId, string messageId, Target image,
        StoredMessage[]? branch, CancellationToken token)
    {
        if (branch == null)
        {
            if (runtime.Store.ReadSnapshot(conversationId) is not { } graph) return null;
            branch = DesktopRuntime.SelectedMessages(graph).ToArray();
        }
        int index = Array.FindIndex(branch, row => row.Id == messageId && row.ConversationId == conversationId);
        if (index < 0) return null;
        var visible = branch.Take(index + 1).Where(row => row.ConversationId == conversationId);
        if (FindCopy(runtime.Paths.Root, image, visible) is { } copy)
        {
            await using var stream = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }
        if (image.Server == "LOCAL SANDBOX" ||
            image.Server.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase)) return null;
        return await runtime.ReadConchPictureAsync(conversationId, image.Server, image.Path, token).ConfigureAwait(false);
    }

    private async Task<byte[]?> DownloadAsync(string address, CancellationToken token)
    {
        var uri = WebTransport.Validate(address, true);
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            // The dedicated handler dials only validated public addresses, including on each redirect.
            if (!uri.IsDefaultPort || uri.IsLoopback || uri.HostNameType == UriHostNameType.Unknown ||
                uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return null;
            using var response = await network.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } next) return null;
                uri = WebTransport.Validate(new Uri(uri, next).AbsoluteUri, true);
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > MaxBytes) return null;
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        return null;
    }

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

    public static bool IsVideo(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl)) return false;
        string link = raw.Trim().Trim('<', '>');
        if (Path.GetExtension(link.Split('?', '#')[0]).ToLowerInvariant() is not
            (".mp4" or ".webm" or ".mov" or ".mkv" or ".m4v" or ".avi" or ".3gp" or ".ogv")) return false;
        if (Uri.TryCreate(link, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            return url.Host.Length > 0 && url.UserInfo.Length == 0;
        return link.StartsWith("shell://", StringComparison.OrdinalIgnoreCase) ||
            (link.StartsWith('/') && !link.StartsWith("//") && Path.IsPathFullyQualified(link)) ||
            link.StartsWith("/home/agora/") || link.StartsWith("/mnt/shared/") ||
            link.StartsWith("/storage/") || link.StartsWith("/sdcard/") ||
            link.Length > 3 && char.IsAsciiLetter(link[0]) && link[1] == ':' && link[2] is '/' or '\\';
    }

    public static string? VideoBlock(string text)
    {
        text = text.Trim();
        if (text.StartsWith("<video", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(text, """^<video\b[^>]*?\s+src\s*=\s*["']([^"']+)["'][^>]*>(?:\s*</video>)?$""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            return match.Success && IsVideo(match.Groups[1].Value) ? match.Groups[1].Value : null;
        }
        return !text.Any(char.IsWhiteSpace) && IsVideo(text) ? text : null;
    }

    private static (string Video, string? Poster)? AttachedVideo(string home, string link, IEnumerable<StoredMessage> branch)
    {
        var name = Uri.UnescapeDataString(link).Replace('\\','/');
        string prefix = $"shell://{LocalShellTools.ServerName}/";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = LocalShellTools.FromLink(name[prefix.Length..]);
        if (!Path.IsPathFullyQualified(name) || name.StartsWith("//")) return null;
        var media = Path.Combine(home, "media");
        foreach (var row in branch.Where(x => x.Role == StoredMessageRole.User))
        {
            var payload = row.Payload.Element;
            if (!payload.TryGetProperty("attachmentMeta", out var meta) || meta.ValueKind != JsonValueKind.String) continue;
            using var json = JsonDocument.Parse(meta.GetString()!);
            if (!json.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "video" ||
                    !item.TryGetProperty("originalUri", out var uri) || uri.GetString() is not { } file ||
                    !file.Replace('\\','/').Equals(name, ExecutionPlatform.Current.PathComparison) ||
                    !SqliteConversationStore.IsManagedAttachment(file, media)) continue;
                string? poster = null;
                if (item.TryGetProperty("image_index", out var i) && i.TryGetInt32(out int index) &&
                    payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array &&
                    index >= 0 && index < images.GetArrayLength() && images[index].GetString() is { } frame &&
                    SqliteConversationStore.IsManagedAttachment(frame, media)) poster = frame;
                return (file, poster);
            }
        }
        return null;
    }

    // Old peer messages keep a placeholder for sandbox originals. Display receipts
    // are local and never change the conversation or its provider input.
    public async Task<string?> UserVideoAsync(string message, int index, bool cachedOnly, CancellationToken token)
    {
        if (Transfers == null || index < 0) return null;
        try { return await Task.Run(() => Transfers.UserVideo(message, index, token, cachedOnly), token); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException
            or InvalidDataException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { return null; }
    }

    // A poster request must never cause the original video to be transferred.
    public async Task<string?> LoadVideoAsync(string message, string link, bool poster, StoredMessage[] branch,
        CancellationToken token = default)
    {
        if (!IsVideo(link) || branch.Length == 0 || branch[^1].Id != message || branch[^1].Role != StoredMessageRole.Model)
            return null;
        try
        {
            return await Task.Run(async () =>
            {
                if (AttachedVideo(runtime.Paths.Root, link, branch) is { } local)
                {
                    Transfers?.Publish(message, link, AnswerTransfers.Video, 0, local.Video);
                    if (local.Poster != null) Transfers?.Publish(message, link, AnswerTransfers.Poster, 0, local.Poster);
                    return poster ? local.Poster : local.Video;
                }
                return Transfers == null ? null : await Transfers.Pull(message, link,
                    poster ? AnswerTransfers.Poster : AnswerTransfers.Video, 0, token, fallback: true);
            }, token);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or
            JsonException or UnauthorizedAccessException) { return null; }
    }

    internal async Task<string?> WebFileAsync(string conversation, string id, string link, int start, bool videoOnly,
        CancellationToken token, string? preview = null)
    {
        if (preview is not (null or "poster" or "local") || (preview != null && !videoOnly)) return null;
        var graph = runtime.Store.ReadSnapshot(conversation);
        if (graph == null) return null;
        var path = DesktopRuntime.SelectedMessages(graph).ToArray();
        int pos = Array.FindIndex(path, row => row.Id == id);
        if (pos < 0 || path[pos].Role != StoredMessageRole.Model || !DesktopRuntime.IsVisibleMessage(path[pos])) return null;
        var source = Document(DesktopRuntime.ResolveDisplayMessage(graph, path[pos]), "answer");
        if (source == null || start < 0 || start >= source.Length) return null;
        var parsed = Markdown.Parse(source, Pipeline);
        bool match = parsed.Descendants<LinkInline>().Any(i => i.Span.Start >= start && i.Url == link) ||
            parsed.Descendants<LeafBlock>().Any(b => b is ParagraphBlock or HtmlBlock && b.Span.Start >= start &&
                VideoBlock(source[b.Span.Start..(b.Span.End + 1)]) == link);
        if (!match && !videoOnly)
            match = parsed.Descendants<LiteralInline>().Any(i => i.Content.ToString().Trim() == link);
        if (!match) return null;
        if (IsVideo(link))
        {
            if (preview == "local") return AttachedVideo(runtime.Paths.Root, link, path[..(pos + 1)])?.Video;
            return await LoadVideoAsync(id, link, preview == "poster", path[..(pos + 1)], token);
        }
        return videoOnly ? null : ManagedCopy(runtime.Paths.Root, link, path[..(pos + 1)]);
    }
}
