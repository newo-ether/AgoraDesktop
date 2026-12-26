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
public sealed partial class MarkdownMedia : IAsyncDisposable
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
}
