using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private BrowserDraftTarget? current;
    private void PublishTarget(BrowserDraftTarget? target)
    {
        current?.Retire();
        ObserveQueue(null);
        Volatile.Write(ref current, target);
        if (token.IsCancellationRequested) target?.Retire();
    }
    private readonly BrowserAttachments transfers = new(runtime);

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
        json["id"] = current is { } owner ? transfers.BrowserId(owner, item) : item.Id;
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

    internal Task AttachmentAsync(HttpContext context, CancellationToken cancellation) =>
        transfers.HandleAsync(Id, Volatile.Read(ref current), context, cancellation);

    private async Task ChangeAttachmentAsync(JsonElement command)
    {
        if (current is not { Retired: false } owner || Text(command, "attachmentId") is not { } id ||
            owner.Find(id) is not { } item || item.AsFile && Text(command, "type") != "attachment_remove") return;
        var target = new ComposerAttachmentTarget(owner.Owner, owner.Epoch, item.Id, Expected: item, Lifetime: token);
        switch (Text(command, "type"))
        {
            case "attachment_retry": runtime.Imports.Retry(target); break;
            case "attachment_remove": runtime.Imports.Remove(target); break;
            case "attachment_pdf":
                runtime.Imports.SelectPdf(target, Value(command, "pages").EnumerateArray().Select(page => page.GetInt32()).ToArray());
                break;
            case "attachment_video":
                await runtime.Imports.SelectVideoAsync(target, checked((int)Number(command, "frameCount")), Number(command, "intervalMs"), token);
                break;
        }
    }
}
