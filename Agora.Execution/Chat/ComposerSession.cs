using Agora.Storage;

namespace Agora.Execution;

// A mounted surface can subscribe to draft invalidations and create an
// owner-scoped editor. It cannot freeze or mutate an arbitrary draft directly.
public interface IComposerEditors
{
    event Action<string>? ComposerDraftChanged;
    event Action<string, Exception>? SaveFailed;
    ComposerSession CreateEditor(string owner);
}

// A session is bound to one mounted editor. Switching away and back creates a
// new session even for the same durable owner. An admitted send can outlive it.
public sealed class ComposerSession
{
    private readonly ComposerCommands composer;
    private readonly ComposerTextWriter writer;
    private long request;
    private volatile bool detached;
    public string Owner { get; }
    public long Epoch { get; }
    public ComposerDraft Draft { get; private set; } = ComposerDraft.Empty;
    private bool opened;
    public NewChatPolicy Policy => composer.Drafts.NewChatSync;
    public bool NewChat => Owner == "new-chat";
    public bool Current => opened && !detached && Epoch == composer.Drafts.CaptureDraftEpoch(Owner);

    public ComposerSession(DesktopRuntime runtime, string owner)
    {
        composer = runtime.Composer;
        writer = runtime.DraftWriter;
        Owner = owner;
        Epoch = composer.Drafts.CaptureDraftEpoch(owner);
    }

    // Bind the destination before reading storage. Failed reads keep the new
    // editor inactive and must never leave the previous owner's editor writable.
    public void Open()
    {
        if (opened || detached) throw new InvalidOperationException("Composer already opened or detached.");
        Draft = writer.WithPendingText(Owner, Epoch, composer.OpenComposerDraft(Owner));
        opened = true;
    }

    public void Detach() => detached = true;

    private ComposerAttachmentTarget Target(DraftAttachment item) => new(Owner, Epoch, item.Id, this, item);

    // Keep the epoch captured by the picker, even across delayed enumeration.
    // Once admitted, staging may finish after a navigation to a different chat.
    public Task ImportFilesAsync(IEnumerable<string> sources, bool images, CancellationToken token = default) =>
        Current ? composer.Imports.AddFilesAsync(Owner, sources, images ? "image" : "file", token, Epoch)
            : Task.CompletedTask;

    public Task ImportBitmapAsync(string name, Stream content, CancellationToken token = default) =>
        Current ? composer.Imports.UploadAsync(Owner, Path.GetFileName(name), content, "image", token, Epoch)
            : Task.CompletedTask;

    public void Retry(DraftAttachment item) => composer.Imports.Retry(Target(item));
    public void Remove(DraftAttachment item) => composer.Imports.Remove(Target(item));
    public bool SelectPdf(DraftAttachment item, IReadOnlyList<int> pages) =>
        composer.Imports.SelectPdf(Target(item), pages);
    public Task<bool> SelectVideoAsync(DraftAttachment item, int frames, long intervalMs, CancellationToken token = default) =>
        composer.Imports.SelectVideoAsync(Target(item), frames, intervalMs, token);

    public void Edit(string text)
    {
        if (!Current) return;
        writer.Queue(Owner, text, Epoch);
        Draft = writer.WithPendingText(Owner, Epoch, Draft);
    }

    public void ChooseSync(string pair)
    {
        if (!NewChat || !Current) throw new SyncScopeChangedException();
        var changed = composer.ChooseNewChatSync(Owner, pair);
        Draft = writer.WithPendingText(Owner, Epoch, changed);
    }

    // Mutations publish owner-only notifications. Read off the UI thread and merge
    // pending edits only when publishing the newest result back on the caller.
    public async Task<bool> RefreshAsync()
    {
        if (!Current) return false;
        var revision = ++request;
        var draft = await Task.Run(() => composer.ReadComposerDraft(Owner));
        if (!Current || request != revision || draft.Revision < Draft.Revision) return false;
        Draft = writer.WithPendingText(Owner, Epoch, draft);
        return true;
    }

    public async Task<FrozenComposerInput> FreezeAsync()
    {
        if (!Current) throw new InvalidOperationException("Composer owner changed.");
        var selected = Draft.Attachments;
        var frozen = await writer.FreezeAsync(Owner, Epoch);
        if (!DraftAttachment.MatchesSelection(selected, frozen.Attachments))
            throw new InvalidOperationException("Attachment selection changed before submission.");
        return frozen;
    }

    public Task<SendReceipt> SubmitAsync(FrozenComposerInput input, string conversation,
        OpenAiChatConfiguration configuration, CancellationToken token, Action committing,
        VoiceTurnInput? voice = null, string? voicePair = null)
    {
        if (!Current || input.Owner != Owner || input.Epoch != Epoch || !NewChat && Owner != conversation)
            throw new InvalidOperationException("Composer owner changed.");
        if (voice != null && NewChat && input.SyncPair == null && !string.IsNullOrEmpty(voicePair))
        {
            ChooseSync(voicePair);
            input = input with { SyncPair = voicePair };
        }
        // SendComposerInputAsync validates frozen attachments and handles cancellation
        // up to admission. After handoff the mailbox, not the editor, owns completion.
        return Task.Run(() => composer.SendComposerInputAsync(input, conversation, configuration, token, committing, voice), token);
    }

    public async Task<string?> AfterAdmissionAsync(string conversation)
    {
        // Never move whatever the next New Chat editor happens to own. On the UI
        // context the last pending-text check and the durable owner transfer are one
        // operation with respect to keystrokes and navigation.
        if (!Current) return null;
        if (!NewChat) return Owner;
        while (Current && writer.PendingText(Owner, Epoch) != null)
            await writer.FreezeAsync(Owner, Epoch);
        if (!Current) return null;
        composer.MoveComposerDraft(Owner, conversation);
        return conversation;
    }
}
