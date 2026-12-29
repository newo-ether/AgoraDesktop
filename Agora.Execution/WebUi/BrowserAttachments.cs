using System.Collections.Concurrent;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

// Aliases belong to a connection. Explicit retries after reopening a chat can
// carry the original upload ID, but no other owner can inherit its file.
internal sealed class BrowserAttachments(DesktopRuntime runtime)
{
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly ConcurrentDictionary<(string Owner, long Epoch, string Id, string Source), string> aliases = new();

    internal string BrowserId(BrowserDraftTarget target, DraftAttachment item) =>
        aliases.GetValueOrDefault((target.Owner, target.Epoch, item.Id, item.StagedPath), item.Id);

    internal async Task<string> UploadAsync(BrowserDraftTarget target, string name, Stream input, bool asFile,
        string alias, CancellationToken token)
    {
        await serial.WaitAsync(token);
        try
        {
            if (target.Retired) throw new InvalidOperationException("Upload was retired.");
            var attachments = runtime.ReadComposerDraft(target.Owner).Attachments;
            foreach (var key in aliases.Keys)
                if (key.Owner == target.Owner && (key.Epoch != target.Epoch ||
                    !attachments.Any(item => item.Id == key.Id && item.StagedPath == key.Source)))
                    aliases.TryRemove(key, out _);
            if (attachments.Any(item => BrowserId(target, item) == alias)) throw new DuplicateUploadException();
            if (attachments.Count >= BrowserDraftTarget.MaxAttachments) throw new InvalidDataException("Attachment limit exceeded.");
            return await runtime.Imports.UploadAsync(target.Owner, name, input, asFile ? "file" : NativeDraftMediaProcessor.FileType(name),
                token, target.Epoch, tryAppend: (item, pair, ct) =>
                {
                    // A projection can see the commit before the HTTP response.
                    // Publish the alias first and roll it back on failed admission.
                    var key = (target.Owner, target.Epoch, item.Id, item.StagedPath);
                    bool appended = false;
                    aliases[key] = alias;
                    try { return appended = target.TryAppend(runtime.Store, item, pair, ct); }
                    finally { if (!appended) aliases.TryRemove(key, out _); }
                });
        }
        finally { serial.Release(); }
    }

    internal async Task HandleAsync(string connection, BrowserDraftTarget? owner, HttpContext context, CancellationToken cancellation)
    {
        var request = context.Request;
        var response = context.Response;
        if (owner == null || !long.TryParse(request.Query["seq"], out long sequence) || owner.Sequence != sequence)
        { response.StatusCode = 409; return; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, owner.Lifetime);
        try { await TransferAttachmentAsync(connection, context, owner, linked.Token); }
        catch (OperationCanceledException) when (owner.Retired && !cancellation.IsCancellationRequested)
        {
            if (response.HasStarted) context.Abort();
            else response.StatusCode = 409;
        }
    }

    private async Task TransferAttachmentAsync(string connection, HttpContext context, BrowserDraftTarget owner, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var request = context.Request;
        var response = context.Response;
        var parts = request.Path.Value!.Split('/');
        if (request.Method == "POST" && parts.Length == 4)
        {
            string name = request.Query["name"].ToString();
            if (name.Length is 0 or > 160 || name.Any(char.IsControl) || name.Contains('\\') || name.Contains('/') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !long.TryParse(request.Query["uploadId"], out long number) ||
                request.ContentType != "application/octet-stream")
            { response.StatusCode = 400; return; }
            if (request.ContentLength > 20 * 1024 * 1024) { response.StatusCode = 413; return; }
            try
            {
                await UploadAsync(owner, name, request.Body, request.Query["type"] == "file", $"web-{connection}-{number}", cancellation);
                response.StatusCode = 204;
            }
            catch (InvalidDataException) { response.StatusCode = 413; }
            catch (DuplicateUploadException) { response.StatusCode = 409; }
            catch (InvalidOperationException)
            {
                response.StatusCode = owner.Retired ? 409 : 400;
            }
            return;
        }
        if (request.Method != "GET" || parts is not [_, _, _, _, var browserId, var kind, var index] ||
            !int.TryParse(index, out var position) || position < 0)
        { response.StatusCode = 404; return; }
        var item = owner.Find(browserId);
        if (item == null || item.AsFile && item.Type != "image" || !Guid.TryParseExact(item.Id, "N", out _) ||
            !runtime.ReadComposerDraft(owner.Owner).Attachments.Any(item.SameVersion) ||
            runtime.Store.CaptureDraftEpoch(owner.Owner) != owner.Epoch) { response.StatusCode = 404; return; }
        cancellation.ThrowIfCancellationRequested();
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

    private sealed class DuplicateUploadException : InvalidOperationException;
}

// The socket actor publishes one target for both commands and HTTP uploads.
// Retirement cancels outstanding HTTP requests, including requests still
// waiting for the upload semaphore. Do not hold a page lock while waiting
// for SQLite. Admission occurs inside the draft transaction.
internal sealed class BrowserDraftTarget(long sequence, string owner, long epoch, string? chat)
{
    internal const int MaxAttachments = 32;
    internal long Sequence => sequence;
    internal string Owner => owner;
    internal long Epoch => epoch;
    internal string? Chat => chat;
    private readonly CancellationTokenSource lifetime = new();
    internal CancellationToken Lifetime => lifetime.Token;
    internal bool Retired => lifetime.IsCancellationRequested;
    internal void Retire() => _ = lifetime.CancelAsync();

    private volatile (string Id, DraftAttachment Item)[] displayed = [];
    internal void Display((string Id, DraftAttachment Item)[] items) => displayed = items;
    internal DraftAttachment? Find(string id) => displayed.SingleOrDefault(entry => entry.Id == id).Item;
    internal bool Matches(IReadOnlyList<DraftAttachment> items) =>
        DraftAttachment.MatchesSelection(displayed.Select(entry => entry.Item).ToArray(), items);

    internal bool TryAppend(SqliteConversationStore store, DraftAttachment item, string? pair, CancellationToken token)
    {
        if (Retired) return false;
        bool admitted = false;
        var result = store.TryUpdateComposerDraft(owner, epoch, draft =>
        {
            token.ThrowIfCancellationRequested();
            if (Retired) return draft;
            if (draft.Attachments.Count >= MaxAttachments) throw new InvalidDataException("Attachment limit exceeded.");
            admitted = true;
            return draft with { Attachments = draft.Attachments.Append(item).ToArray() };
        }, pair);
        return admitted && result != null;
    }
}
