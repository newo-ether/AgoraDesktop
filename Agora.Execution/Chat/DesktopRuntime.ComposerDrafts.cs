using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record PreparedDraftImage(string Path, string FileName, int Width, int Height);
public sealed record FrozenComposerInput(string Owner, long TextRevision, string Text, IReadOnlyList<DraftAttachment> Attachments, string? SyncPair = null)
{
    internal long? Epoch { get; init; }
}

public sealed partial class DesktopRuntime
{
    public event Action<string>? ComposerDraftChanged;

    public void ConfigureImagePreparer(Func<string, string, CancellationToken, Task<PreparedDraftImage>> prepare) =>
        Imports.Configure(prepare);

    public ComposerDraft ReadComposerDraft(string owner) => Store.ReadComposerDraft(owner);
    public void MoveComposerDraft(string source, string destination)
    {
        Store.MoveComposerDraft(source, destination); NotifyDraft(source); NotifyDraft(destination);
    }
    public ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default)
    {
        var draft = Store.ChooseNewChatSync(owner, pair, epoch, token);
        NotifyDraft(owner);
        return draft;
    }
    public ComposerDraft WriteComposerText(string owner, string text)
    {
        var draft = Store.UpdateComposerDraft(owner,current=>current with { Text=text }); NotifyDraft(owner); return draft;
    }
    public ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null,
        CancellationToken token = default)
    {
        var draft = Store.TryWriteComposerText(owner, text, epoch, initialPair, token);
        if (draft != null) NotifyDraft(owner);
        return draft;
    }
    private void NotifyDraft(string owner)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(ComposerDraftChanged))
        {
            try { observer(owner); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Draft observer failed ({0})", error.GetType().Name);
            }
        }
    }

    public Task AddComposerImagesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        Imports.AddFilesAsync(owner, sources, "image", token);

    public Task AddComposerFilesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        Imports.AddFilesAsync(owner, sources, "file", token);

    public Task AddComposerImageAsync(string owner, string fileName, Stream content, CancellationToken token = default) =>
        Imports.UploadAsync(owner, Path.GetFileName(fileName), content, "image", token);

    public ComposerDraft OpenComposerDraft(string owner) => Imports.Open(owner);

    public FrozenComposerInput FreezeComposerInput(string owner)
    {
        long epoch = Store.CaptureDraftEpoch(owner);
        var draft = ReadComposerDraft(owner);
        if (epoch != Store.CaptureDraftEpoch(owner)) throw new InvalidOperationException("Composer owner changed.");
        return new(owner, draft.TextRevision, draft.Text, draft.Attachments, draft.SyncPair) { Epoch = epoch };
    }
    public async Task<SendReceipt> SendComposerInputAsync(FrozenComposerInput frozen,string conversationId,OpenAiChatConfiguration configuration,
        CancellationToken token = default, Action? submitting = null, VoiceTurnInput? voice = null)
    {
        token.ThrowIfCancellationRequested();
        long epoch = Store.CaptureDraftEpoch(frozen.Owner);
        if (frozen.Epoch != null && frozen.Epoch != epoch) throw new InvalidOperationException("Composer owner changed.");
        var linked = frozen.Attachments.Where(item => item.AsFile).ToArray();
        if (linked.Length != 0 && (configuration.ToolsDisabled || !CanLinkAttachments(conversationId)))
        {
            token.ThrowIfCancellationRequested();
            if (!Imports.ImagesConfigured && linked.Any(item => item.Type == "image"))
                throw new InvalidOperationException("Image import is not configured.");
            var ids = linked.Select(item => item.Id).ToHashSet();
            var fallback = Store.TryUpdateComposerDraft(frozen.Owner, epoch, draft =>
            {
                foreach (var item in linked)
                {
                    if (!draft.Attachments.Any(item.SameVersion))
                        throw new InvalidOperationException("Attachment preparation failed or was cancelled.");
                    if (!SqliteConversationStore.IsManagedAttachment(item.StagedPath, Path.Combine(Paths.Root, "media")))
                        throw new InvalidOperationException("Attachment file unavailable.");
                }
                return draft with
                {
                    Attachments = draft.Attachments.Select(item => ids.Contains(item.Id) && item.AsFile
                        ? item with { AsFile = false, Path = null, State = "processing" } : item).ToArray()
                };
            }) ?? throw new InvalidOperationException("Composer owner changed.");
            // Follow only the fallback that this send initiated.
            frozen = frozen with { Attachments = frozen.Attachments.Select(item => item.AsFile
                ? fallback.Attachments.Single(value => value.Id == item.Id) : item).ToArray() };
            NotifyDraft(frozen.Owner);
            foreach (var item in fallback.Attachments.Where(item => ids.Contains(item.Id) && item.State == "processing"))
                Imports.Start(frozen.Owner, item, epoch);
        }
        if (frozen.Attachments.Any(item => item.State == "selecting")) throw new InvalidOperationException("Finish media selection before Send.");
        var current = await Imports.ResolveAsync(frozen, epoch, token).ConfigureAwait(false);
        // Admission consumes every frozen attachment. A partial send would discard the
        // failed attachment, and a stale snapshot could resend one the user removed.
        var ready = frozen.Attachments.Select(item =>
        {
            var prepared = current.Attachments.SingleOrDefault(value => value.Id == item.Id);
            if (prepared?.State == "selecting")
                throw new InvalidOperationException("Finish media selection before Send.");
            if (prepared is not { State: "ready", Path: not null } || !item.AcceptsPreparation(prepared))
                throw new InvalidOperationException("Attachment preparation failed or was cancelled.");
            return prepared;
        }).ToArray();
        var (images, metadata) = ComposerAttachmentPayload(conversationId, configuration, ready);
        if (voice is not null)
        {
            if (string.IsNullOrWhiteSpace(voice.Transcript) || !string.IsNullOrWhiteSpace(frozen.Text))
                throw new InvalidOperationException("Expected a voice turn and an empty text draft.");
            if (current.TextRevision != frozen.TextRevision || current.Text != frozen.Text ||
                !DraftAttachment.MatchesSelection(ready, current.Attachments))
                throw new InvalidOperationException("The voice draft changed before submission.");
        }
        var admission = voice is null ? null : new VoiceAdmission();
        if (voice?.Jpeg is { } jpeg)
        {
            token.ThrowIfCancellationRequested();
            await admission!.StageFrameAsync(jpeg, Paths.Root, Store.ReleaseVoiceFrame, token).ConfigureAwait(false);
            metadata.Add(new JsonObject { ["type"] = "image", ["file_name"] = "voice-frame.jpg",
                ["storage"] = "app_private", ["image_index"] = images.Count });
            images.Add(admission.FramePath);
        }
        bool handedOff = false;
        try
        {
            var input = new JsonObjectPayload(new JsonObject { ["text"] = voice?.Transcript ?? frozen.Text, ["images"] = images,
                ["attachmentMeta"] = new JsonObject { ["items"] = metadata }.ToJsonString() }.ToJsonString());
            UserInputPayload.Validate(input);
            var consume = new DraftConsumption(frozen.Owner, frozen.TextRevision, frozen.Text,
                ready.Select(item => item.Id).ToArray(), frozen.SyncPair)
                { Epoch = epoch, Prepared = ready, Voice = voice != null };
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref exiting) != 0) throw new OperationCanceledException("Application is closing.");
            submitting?.Invoke();
            var receipt = await SendChatInputAsync(conversationId, input, configuration, consume, CancellationToken.None, admission)
                .ConfigureAwait(false);
            if (receipt.Queued) handedOff = true;
            else if (receipt.Run is not null)
            {
                handedOff = await receipt.Run.Acceptance.ConfigureAwait(false);
                if (!handedOff) await receipt.Run.Completion.ConfigureAwait(false);
            }
            NotifyDraft(frozen.Owner);
            return receipt;
        }
        finally
        {
            if (!handedOff && admission?.FramePath is { } path) Store.ReleaseVoiceFrame(path);
        }
    }

    public async Task<PreparedDraftImage> PrepareDraftImageAsync(string source, string directory, CancellationToken token) =>
        await ModelImagePolicy.From(Settings.Read().Element).PrepareDraftAsync(source, directory, token).ConfigureAwait(false);

    private ComposerAttachmentTarget AttachmentTarget(string owner, string id) =>
        new(owner, Store.CaptureDraftEpoch(owner), id);

    public void RetryComposerImage(string owner, string id) => Imports.Retry(AttachmentTarget(owner, id));

    public void RemoveComposerImage(string owner, string id) => Imports.Remove(AttachmentTarget(owner, id));

    public void SelectComposerPdfPages(string owner, string id, IReadOnlyList<int> pages) =>
        Imports.SelectPdf(AttachmentTarget(owner, id), pages);

    public Task SelectComposerVideoFramesAsync(string owner, string id, int frameCount, long intervalMs, CancellationToken token = default) =>
        Imports.SelectVideoAsync(AttachmentTarget(owner, id), frameCount, intervalMs, token);

    private bool CanLinkAttachments(string conversationId) =>
        ShellEnabled && LocalShellEnabled && ChatSwitch(conversationId, "shellEnabled");

    private (JsonArray Images, JsonArray Metadata) ComposerAttachmentPayload(
        string conversationId, OpenAiChatConfiguration configuration, IEnumerable<DraftAttachment> ready) =>
        ComposerAttachments.Build(conversationId, configuration, ready, CanLinkAttachments, Paths.Root);
}
