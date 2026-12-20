using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record PreparedDraftImage(string Path, string FileName, int Width, int Height);
public sealed record FrozenComposerInput(string Owner, long TextRevision, string Text, IReadOnlyList<DraftAttachment> Attachments, string? SyncPair = null);

public sealed partial class DesktopRuntime
{
    private readonly object draftImportsGate = new();
    private readonly Dictionary<string, Task> draftImports = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource draftImportsStop = new();
    public event Action<string>? ComposerDraftChanged;
    private Func<string,string,CancellationToken,Task<PreparedDraftImage>>? imagePreparer;

    public void ConfigureImagePreparer(Func<string,string,CancellationToken,Task<PreparedDraftImage>> prepare) => imagePreparer = prepare;
    public ComposerDraft ReadComposerDraft(string owner) => Store.ReadComposerDraft(owner);
    public void MoveComposerDraft(string source, string destination)
    {
        Store.MoveComposerDraft(source, destination); NotifyDraft(source); NotifyDraft(destination);
    }
    public ComposerDraft ChooseNewChatSync(string owner, string pair)
    {
        var draft = Store.ChooseNewChatSync(owner, pair);
        NotifyDraft(owner);
        return draft;
    }
    public ComposerDraft WriteComposerText(string owner, string text)
    {
        var draft = Store.UpdateComposerDraft(owner,current=>current with { Text=text }); NotifyDraft(owner); return draft;
    }
    public ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null)
    {
        var draft = Store.TryWriteComposerText(owner, text, epoch, initialPair);
        if (draft != null) NotifyDraft(owner);
        return draft;
    }
    private void NotifyDraft(string owner) => ComposerDraftChanged?.Invoke(owner);

    public Task AddComposerImagesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        AddComposerAttachmentsAsync(owner, sources, "image", token);
    public Task AddComposerFilesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        AddComposerAttachmentsAsync(owner, sources, "file", token);
    private Task AddComposerAttachmentsAsync(string owner, IEnumerable<string> sources, string type, CancellationToken token)
    {
        long epoch = Store.CaptureDraftEpoch(owner);
        var initialPair = Store.NewChatSync.DefaultPair;
        return Task.Run(async () =>
        {
            foreach (string source in sources)
            {
                token.ThrowIfCancellationRequested();
                if (!Path.IsPathFullyQualified(source)) throw new ArgumentException("Image source must be local and absolute.");
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                await StageComposerAttachmentAsync(owner, Path.GetFileName(source), input, type == "file" ? NativeDraftMediaProcessor.FileType(source) : type, token, epoch, initialPair).ConfigureAwait(false);
            }
        },token);
    }

    public Task AddComposerImageAsync(string owner, string fileName, Stream content, CancellationToken token = default)
    {
        return StageComposerAttachmentAsync(owner, Path.GetFileName(fileName), content, "image", token);
    }

    private async Task<string> StageComposerAttachmentAsync(string owner, string fileName, Stream input, string type, CancellationToken token, long? epoch = null, string? initialPair = null)
    {
        epoch ??= Store.CaptureDraftEpoch(owner);
        initialPair ??= Store.NewChatSync.DefaultPair;
        bool asFile = AttachmentAsFile(type) && CanLinkAttachments(owner);
        if (!asFile && type == "image" && imagePreparer is null) throw new InvalidOperationException("Image import is not configured.");
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(Paths.Root, "media", "drafts", id); Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, "source" + Path.GetExtension(fileName));
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                if (input.CanSeek && input.Length - input.Position > 20 * 1024 * 1024) throw new InvalidDataException("Attachment exceeds20MiB.");
                var buffer = new byte[65536]; int count; long total = 0;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    total += count; if (total > 20 * 1024 * 1024) throw new InvalidDataException("Attachment exceeds20MiB.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            var item = new DraftAttachment(id, fileName, staged, asFile ? staged : null,
                asFile ? "ready" : "processing", Type: type, AsFile: asFile);
            if (Store.TryUpdateComposerDraft(owner, epoch.Value,
                current => current with { Attachments = current.Attachments.Append(item).ToArray() }, initialPair) is null)
                throw new InvalidOperationException("The draft was deleted during upload.");
            NotifyDraft(owner);
            if (!asFile) StartDraftImage(owner, item);
            return id;
        }
        catch { if (Directory.Exists(directory)) Directory.Delete(directory, true); throw; }
    }

    private void StartDraftImage(string owner, DraftAttachment item)
    {
        lock (draftImportsGate)
        {
            if (draftImports.ContainsKey(item.Id)) return;
            void Publish(Func<ComposerDraft, ComposerDraft> update) =>
                Store.UpdateComposerDraft(owner, draft => draft.Attachments.Any(value => value.Id == item.Id)
                    ? update(draft) : draft);
            Store.BeginDraftPreparation(item.StagedPath);
            draftImports[item.Id] = Task.Run(async () =>
            {
                try
                {
                    if (item.Type is "pdf" or "video")
                    {
                        var prepared = await NativeDraftMediaProcessor.PrepareAsync(item, draftImportsStop.Token, ModelImagePolicy.From(Settings.Read().Element)).ConfigureAwait(false);
                        Publish(current => current with { Attachments = current.Attachments.Select(value => value.Id == item.Id ? prepared : value).ToArray() });
                    }
                    else if (item.Type == "file")
                    {
                        using var reader = new StreamReader(item.StagedPath, Encoding.UTF8, detectEncodingFromByteOrderMarks:true);
                        var text = new StringBuilder(); var buffer = new char[8192];
                        while (text.Length < 500_000)
                        {
                            int count = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 500_000 - text.Length)), draftImportsStop.Token).ConfigureAwait(false);
                            if (count == 0) break;
                            text.Append(buffer, 0, count);
                        }
                        Publish(current=>current with { Attachments=current.Attachments.Select(value=>value.Id==item.Id
                            ? value with { Path=item.StagedPath,Text=text.ToString(),State="ready",Error=null } : value).ToArray() });
                    }
                    else
                    {
                        var prepared = await imagePreparer!(item.StagedPath,Path.GetDirectoryName(item.StagedPath)!,draftImportsStop.Token).ConfigureAwait(false);
                        Publish(current=>current with { Attachments=current.Attachments.Select(value=>value.Id==item.Id
                            ? value with { Path=prepared.Path,State="ready",Error=null } : value).ToArray() });
                    }
                }
                catch (OperationCanceledException) when (draftImportsStop.IsCancellationRequested)
                {
                    // Exit leaves durable processing work dormant for its owner's next open.
                }
                catch (Exception error)
                {
                    Publish(current=>current with { Attachments=current.Attachments.Select(value=>value.Id==item.Id
                        ? value with { Path=null,State="failed",Error=error.GetType().Name } : value).ToArray() });
                }
                finally
                {
                    Store.EndDraftPreparation(item.StagedPath);
                    lock (draftImportsGate) draftImports.Remove(item.Id);
                    NotifyDraft(owner);
                }
            });
        }
    }

    public void OpenComposerDraft(string owner)
    {
        foreach (var item in ReadComposerDraft(owner).Attachments.Where(item=>item.State=="processing" && (item.Type is "file" or "pdf" or "video" || imagePreparer is not null))) StartDraftImage(owner,item);
    }
    public void RetryComposerImage(string owner,string id)
    {
        var draft = Store.UpdateComposerDraft(owner,current=>current with { Attachments=current.Attachments.Select(item=>item.Id==id
            ? item with { State="processing",Error=null } : item).ToArray() });
        NotifyDraft(owner); var item = draft.Attachments.SingleOrDefault(item=>item.Id==id);
        if (item is not null) StartDraftImage(owner,item);
    }
    public void RemoveComposerImage(string owner,string id)
    {
        Store.UpdateComposerDraft(owner,current=>current with { Attachments=current.Attachments.Where(item=>item.Id!=id).ToArray() }); NotifyDraft(owner);
    }
    public FrozenComposerInput FreezeComposerInput(string owner)
    {
        var draft = ReadComposerDraft(owner);
        return new(owner,draft.TextRevision,draft.Text,Array.AsReadOnly(draft.Attachments.ToArray()), draft.SyncPair);
    }
    public async Task<SendReceipt> SendComposerInputAsync(FrozenComposerInput frozen,string conversationId,OpenAiChatConfiguration configuration,
        CancellationToken token = default, Action? submitting = null, VoiceTurnInput? voice = null)
    {
        var linked = frozen.Attachments.Where(item => item.AsFile).ToArray();
        if (linked.Length != 0 && (configuration.ToolsDisabled || !CanLinkAttachments(conversationId)))
        {
            token.ThrowIfCancellationRequested();
            if (imagePreparer is null && linked.Any(item => item.Type == "image"))
                throw new InvalidOperationException("Image import is not configured.");
            var ids = linked.Select(item => item.Id).ToHashSet();
            var fallback = Store.UpdateComposerDraft(frozen.Owner, draft =>
            {
                foreach (var item in draft.Attachments.Where(item => ids.Contains(item.Id)))
                    if (!SqliteConversationStore.IsManagedAttachment(item.StagedPath, Path.Combine(Paths.Root, "media")))
                        throw new InvalidOperationException("Attachment file unavailable.");
                return draft with
                {
                    Attachments = draft.Attachments.Select(item => ids.Contains(item.Id) && item.AsFile
                        ? item with { AsFile = false, Path = null, State = "processing" } : item).ToArray()
                };
            });
            NotifyDraft(frozen.Owner);
            foreach (var item in fallback.Attachments.Where(item => ids.Contains(item.Id) && item.State == "processing"))
                StartDraftImage(frozen.Owner, item);
        }
        if (frozen.Attachments.Any(item => item.State == "selecting")) throw new InvalidOperationException("Finish media selection before Send.");
        Task[] imports; lock(draftImportsGate) imports=frozen.Attachments.Where(item=>draftImports.ContainsKey(item.Id)).Select(item=>draftImports[item.Id]).ToArray();
        await Task.WhenAll(imports).WaitAsync(token).ConfigureAwait(false);
        var current = ReadComposerDraft(frozen.Owner);
        // Admission consumes every frozen attachment ID. A partial send would discard the
        // failed attachment, and a stale snapshot could resend one the user removed.
        var ready = frozen.Attachments.Select(item =>
        {
            var prepared = current.Attachments.SingleOrDefault(value => value.Id == item.Id);
            if (prepared?.State == "selecting")
                throw new InvalidOperationException("Finish media selection before Send.");
            if (prepared is not { State: "ready", Path: not null })
                throw new InvalidOperationException("Attachment preparation failed or was cancelled.");
            return prepared;
        }).ToArray();
        var images = new JsonArray(); var metadata = new JsonArray();
        foreach (var item in ready)
        {
            var meta = new JsonObject { ["type"] = item.Type, ["file_name"] = item.FileName, ["storage"] = "app_private" };
            if (item.AsFile)
            {
                if (configuration.ToolsDisabled || !CanLinkAttachments(conversationId) ||
                    !SqliteConversationStore.IsManagedAttachment(item.StagedPath, Path.Combine(Paths.Root, "media")))
                    throw new InvalidOperationException("Attachment file unavailable.");
                meta["originalUri"] = item.StagedPath;
                meta["file_size"] = new FileInfo(item.StagedPath).Length;
            }
            else if (item.Type == "file") meta["text_content"] = item.Text;
            else
            {
                meta["image_index"] = images.Count;
                if (item.Type is "pdf" or "video")
                {
                    var artifacts = item.Artifacts ?? throw new InvalidDataException("Prepared media artifacts are missing.");
                    if (artifacts.Count == 0) throw new InvalidDataException("Prepared media artifacts are empty.");
                    foreach (string path in artifacts) images.Add(path);
                    meta["page_count"] = artifacts.Count; meta["originalUri"] = item.StagedPath;
                    if (item.Type == "pdf") meta["page_indices"] = JsonSerializer.SerializeToNode(item.SelectedPages);
                    else { meta["video_duration_ms"] = item.DurationMs; meta["frame_count"] = artifacts.Count; meta["interval_ms"] = item.IntervalMs; }
                }
                else images.Add(item.Path);
            }
            metadata.Add(meta);
        }
        if (voice is not null)
        {
            if (string.IsNullOrWhiteSpace(voice.Transcript) || !string.IsNullOrWhiteSpace(frozen.Text))
                throw new InvalidOperationException("Expected a voice turn and an empty text draft.");
            var snapshot = FreezeComposerInput(frozen.Owner);
            if (snapshot.TextRevision != frozen.TextRevision || snapshot.Text != frozen.Text ||
                !snapshot.Attachments.Select(a => a.Id).SequenceEqual(frozen.Attachments.Select(a => a.Id)))
                throw new InvalidOperationException("The voice draft changed before submission.");
        }
        var admission = voice is null ? null : new VoiceAdmission();
        if (voice?.Jpeg is { } jpeg)
        {
            token.ThrowIfCancellationRequested();
            admission!.FramePath = await StageVoiceFrameAsync(jpeg, token).ConfigureAwait(false);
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
                frozen.Attachments.Select(item => item.Id).ToArray(), frozen.SyncPair);
            token.ThrowIfCancellationRequested();
            submitting?.Invoke();
            var receipt = await SendChatInputAsync(conversationId, input, configuration, consume, CancellationToken.None, admission)
                .ConfigureAwait(false);
            if (receipt.Queued)
            {
                handedOff = true;
                Store.ConsumeComposerDraft(consume);
            }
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
    private async Task StopComposerImportsAsync()
    {
        draftImportsStop.Cancel(); Task[] tasks; lock(draftImportsGate) tasks=draftImports.Values.ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false); draftImportsStop.Dispose();
    }
}
