using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    internal Task<string> UploadWebUiAsync(string owner, string name, Stream input, bool asFile, CancellationToken token, long epoch) =>
        StageComposerAttachmentAsync(owner, name, input, asFile ? "file" : NativeDraftMediaProcessor.FileType(name), token, epoch);
}

internal sealed partial class WebBrowserSession
{
    private sealed record TargetSnapshot(long Sequence, string Owner, long Epoch, string? Chat);
    private TargetSnapshot? current;
    private readonly ConcurrentDictionary<string, string> uploadedIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim uploads = new(1, 1);

    private string BrowserId(DraftAttachment item) => uploadedIds.GetValueOrDefault(item.Id, item.Id);

    private object Attachment(DraftAttachment item) => new
    {
        id = BrowserId(item), item.Type, name = item.FileName, state = item.State == "selecting" ? "PROCESSING" : item.State.ToUpperInvariant(),
        storage = "APP_PRIVATE", unavailable = false, staged = true, item.PageCount, item.DurationMs,
        item.FrameCount, item.IntervalMs, item.Text, item.SelectedPages, originalPages = item.SelectedPages,
        pagePreviewCount = item.Type == "pdf" ? item.Previews?.Count ?? 0 : 0,
        framePreviewCount = item.Type == "video" ? item.Artifacts?.Count ?? 0 : 0,
        defaultFrameCount = NativeDraftMediaProcessor.DefaultFrameCount(item.DurationMs ?? 0),
        canEmbed = true, canChange = false, canLink = false, preparedImageCount = item.Artifacts?.Count ?? 0
    };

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
                if (runtime.ReadComposerDraft(owner.Owner).Attachments.Count >= 32) { response.StatusCode = 413; return; }
                string id = await runtime.UploadWebUiAsync(owner.Owner, name, request.Body, request.Query["type"] == "file", cancellation, owner.Epoch);
                uploadedIds[id] = $"web-{Id}-{number}";
                DraftChanged(owner.Owner);
                response.StatusCode = 204;
            }
            catch (InvalidDataException) { response.StatusCode = 413; }
            catch (InvalidOperationException) { response.StatusCode = 400; }
            finally { uploads.Release(); }
            return;
        }
        if (request.Method != "GET" || parts is not [_, _, _, _, var browserId, var kind, var index] ||
            !int.TryParse(index, out var position) || position < 0)
        { response.StatusCode = 404; return; }
        var item = runtime.ReadComposerDraft(owner.Owner).Attachments.SingleOrDefault(entry => BrowserId(entry) == browserId);
        if (item == null || !Guid.TryParseExact(item.Id, "N", out _)) { response.StatusCode = 404; return; }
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
