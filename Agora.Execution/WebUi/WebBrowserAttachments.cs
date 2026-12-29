using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    internal Task<string> UploadWebUiAsync(BrowserDraftTarget target, string name, Stream input, bool asFile, CancellationToken token) =>
        Imports.UploadAsync(target.Owner, name, input, asFile ? "file" : NativeDraftMediaProcessor.FileType(name),
            token, target.Epoch, tryAppend: (item, pair, ct) => target.TryAppend(Store, item, pair, ct));
}

// The socket actor publishes one target for both commands and HTTP uploads.
// Never hold this gate during stream I/O. Retirement and the short SQLite
// append are ordered even when the next Open chooses the very same draft.
internal sealed class BrowserDraftTarget(long sequence, string owner, long epoch, string? chat)
{
    internal const int MaxAttachments = 32;
    internal long Sequence => sequence;
    internal string Owner => owner;
    internal long Epoch => epoch;
    internal string? Chat => chat;
    private readonly object gate = new();
    private bool retired;

    internal bool Retired { get { lock (gate) return retired; } }
    internal void Retire() { lock (gate) retired = true; }

    internal bool TryAppend(SqliteConversationStore store, DraftAttachment item, string? pair, CancellationToken token)
    {
        lock (gate)
        {
            if (retired) return false;
            token.ThrowIfCancellationRequested();
            return store.TryUpdateComposerDraft(owner, epoch, draft =>
            {
                token.ThrowIfCancellationRequested();
                if (draft.Attachments.Count >= MaxAttachments) throw new InvalidDataException("Attachment limit exceeded.");
                return draft with { Attachments = draft.Attachments.Append(item).ToArray() };
            }, pair) != null;
        }
    }
}

internal sealed partial class WebBrowserSession
{
    private BrowserDraftTarget? current;
    private void PublishTarget(BrowserDraftTarget? target)
    {
        current?.Retire();
        Volatile.Write(ref current, target);
    }
    private readonly ConcurrentDictionary<string, string> uploadedIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim uploads = new(1, 1);

    private string BrowserId(DraftAttachment item) => uploadedIds.GetValueOrDefault(item.Id, item.Id);

    // Android viewmodel/ComposerAttachmentProjection.kt PDF_EAGER_PAGES: a PDF this long is
    // not pre-rendered and the browser opens the page picker instead.
    private const int PdfEagerPages = 24;
    // Android HeuristicPixelImageCost.MISSING_DIMENSIONS_RESERVATION: the same provisional
    // reservation the desktop context estimator prices each image at.
    private const int ImageReservationTokens = 1024;

    // Android WebUiSync.kt composer attachments: every field the browser's composer reads,
    // with absent values omitted exactly like the phone's serialized frames.
    internal JsonObject Attachment(DraftAttachment item)
    {
        bool ready = item.State == "ready";
        int prepared = item.Type switch
        {
            "pdf" or "video" => item.Artifacts?.Count ?? 0,
            "file" => 0,
            _ => ready && item.Path is not null ? 1 : 0
        };
        var json = new JsonObject
        {
            ["canChange"] = false, ["canLink"] = false, ["canEmbed"] = true, ["blocked"] = false
        };
        if (!item.AsFile && item.Type != "file")
        {
            json["tokensPerImage"] = ImageReservationTokens;
            if (prepared > 0)
            {
                json["preparedImageCount"] = prepared;
                json["preparedImageTokens"] = ImageReservationTokens * prepared;
            }
        }
        json["lazyPages"] = (item.PageCount ?? 0) > PdfEagerPages;
        if (item.SelectedPages is { } original) json["originalPages"] = Pages(original);
        json["id"] = BrowserId(item);
        json["type"] = item.AsFile && item.Type != "image" ? "file" : item.Type;
        json["name"] = item.FileName;
        json["state"] = item.State == "selecting" ? "PROCESSING" : item.State.ToUpperInvariant();
        json["storage"] = "APP_PRIVATE";
        json["unavailable"] = false;
        if (item.PageCount is { } pages) json["pageCount"] = pages;
        if (item.DurationMs is { } duration) json["durationMs"] = duration;
        if (item.FrameCount is { } frames) json["frameCount"] = frames;
        if (item.IntervalMs is { } interval) json["intervalMs"] = interval;
        json["staged"] = true;
        if (item.Type == "file" && ready && item.Text is { } text) json["text"] = text;
        if (item.SelectedPages is { } selected) json["selectedPages"] = Pages(selected);
        json["pagePreviewCount"] = item.Type == "pdf" ? item.Previews?.Count ?? 0 : 0;
        json["framePreviewCount"] = item.Type == "video" ? item.Artifacts?.Count ?? 0 : 0;
        if (item.DurationMs is { } video) json["defaultFrameCount"] = NativeDraftMediaProcessor.DefaultFrameCount(video);
        return json;
    }

    private static JsonArray Pages(IReadOnlyList<int> pages) =>
        new(pages.Order().Select(page => (JsonNode?)JsonValue.Create(page)).ToArray());

    internal async Task AttachmentAsync(HttpContext context, CancellationToken cancellation)
    {
        var request = context.Request;
        var response = context.Response;
        var owner = Volatile.Read(ref current);
        if (owner == null || !long.TryParse(request.Query["seq"], out long sequence) || owner.Sequence != sequence)
        { response.StatusCode = 409; return; }
        var parts = request.Path.Value!.Split('/');
        if (request.Method == "POST" && parts.Length == 4)
        {
            string name = request.Query["name"].ToString();
            if (name.Length is 0 or > 160 || name.Any(char.IsControl) || name.Contains('\\') || name.Contains('/') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !long.TryParse(request.Query["uploadId"], out long number) ||
                request.ContentType != "application/octet-stream")
            { response.StatusCode = 400; return; }
            if (request.ContentLength > 20 * 1024 * 1024) { response.StatusCode = 413; return; }
            await uploads.WaitAsync(cancellation);
            try
            {
                if (!ReferenceEquals(owner, Volatile.Read(ref current))) { response.StatusCode = 409; return; }
                if (runtime.ReadComposerDraft(owner.Owner).Attachments.Count >= BrowserDraftTarget.MaxAttachments)
                { response.StatusCode = 413; return; }
                string id = await runtime.UploadWebUiAsync(owner, name, request.Body, request.Query["type"] == "file", cancellation);
                uploadedIds[id] = $"web-{Id}-{number}";
                DraftChanged(owner.Owner);
                response.StatusCode = 204;
            }
            catch (InvalidDataException) { response.StatusCode = 413; }
            catch (InvalidOperationException)
            {
                response.StatusCode = owner.Retired ? 409 : 400;
            }
            finally { uploads.Release(); }
            return;
        }
        if (request.Method != "GET" || parts is not [_, _, _, _, var browserId, var kind, var index] ||
            !int.TryParse(index, out var position) || position < 0)
        { response.StatusCode = 404; return; }
        var item = runtime.ReadComposerDraft(owner.Owner).Attachments.SingleOrDefault(entry => BrowserId(entry) == browserId);
        if (item == null || item.AsFile && item.Type != "image" || !Guid.TryParseExact(item.Id, "N", out _)) { response.StatusCode = 404; return; }
        var file = kind switch
        {
            "source" when position == 0 && item.Type is "image" or "video" => item.StagedPath,
            "page" when item.Type == "pdf" => item.Previews?.ElementAtOrDefault(position),
            "frame" when item.Type == "video" => item.Artifacts?.ElementAtOrDefault(position),
            _ => null
        };
        string directory = Path.GetFullPath(Path.Combine(runtime.Paths.Root, "media", "drafts", item.Id)) + Path.DirectorySeparatorChar;
        if (file == null || !Path.GetFullPath(file).StartsWith(directory, StringComparison.Ordinal) || !File.Exists(file))
        { response.StatusCode = 404; return; }
        string? mime = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp",
            ".gif" => "image/gif", ".bmp" => "image/bmp", ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm",
            ".mov" => "video/quicktime", _ => null
        };
        if (mime == null) { response.StatusCode = 404; return; }
        response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        response.ContentType = mime;
        response.ContentLength = stream.Length;
        await stream.CopyToAsync(response.Body, cancellation);
    }

    private async Task ChangeAttachmentAsync(JsonElement command)
    {
        var item = runtime.ReadComposerDraft(Owner).Attachments.Single(entry => BrowserId(entry) == Text(command, "attachmentId"));
        if (item.AsFile && Text(command, "type") != "attachment_remove") return;
        switch (Text(command, "type"))
        {
            case "attachment_retry": runtime.RetryComposerImage(Owner, item.Id); break;
            case "attachment_remove": runtime.RemoveComposerImage(Owner, item.Id); break;
            case "attachment_pdf":
                runtime.SelectComposerPdfPages(Owner, item.Id, Value(command, "pages").EnumerateArray().Select(page => page.GetInt32()).ToArray());
                break;
            case "attachment_video":
                await runtime.SelectComposerVideoFramesAsync(Owner, item.Id, checked((int)Number(command, "frameCount")), Number(command, "intervalMs"), token);
                break;
        }
    }
}
