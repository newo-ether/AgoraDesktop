using Agora.Storage;

namespace Agora.Execution;

// A session is bound to one mounted editor. Switching away and back creates a
// new session even for the same durable owner. An admitted send can outlive it.
public sealed class ComposerSession
{
    private readonly DesktopRuntime runtime;
    private long request;
    private volatile bool detached;
    public string Owner { get; }
    public long Epoch { get; }
    public ComposerDraft Draft { get; private set; } = ComposerDraft.Empty;
    private bool opened;
    public NewChatPolicy Policy => runtime.Store.NewChatSync;
    public bool NewChat => Owner == "new-chat";
    public bool Current => opened && !detached && Epoch == runtime.Store.CaptureDraftEpoch(Owner);

    public ComposerSession(DesktopRuntime runtime, string owner)
    {
        this.runtime = runtime;
        Owner = owner;
        Epoch = runtime.Store.CaptureDraftEpoch(owner);
    }

    // Bind the destination before reading storage. Failed reads keep the new
    // editor inactive and must never leave the previous owner's editor writable.
    public void Open()
    {
        if (opened || detached) throw new InvalidOperationException("Composer already opened or detached.");
        Draft = runtime.DraftWriter.WithPendingText(Owner, Epoch, runtime.OpenComposerDraft(Owner));
        opened = true;
    }

    public void Detach() => detached = true;

    private ComposerAttachmentTarget Target(DraftAttachment item) => new(Owner, Epoch, item.Id, this, item);

    public void Retry(DraftAttachment item) => runtime.RetryComposerImage(Target(item));
    public void Remove(DraftAttachment item) => runtime.RemoveComposerImage(Target(item));
    public bool SelectPdf(DraftAttachment item, IReadOnlyList<int> pages) =>
        runtime.SelectComposerPdfPages(Target(item), pages);
    public Task<bool> SelectVideoAsync(DraftAttachment item, int frames, long intervalMs, CancellationToken token = default) =>
        runtime.SelectComposerVideoFramesAsync(Target(item), frames, intervalMs, token);

    public void Edit(string text)
    {
        if (!Current) return;
        runtime.DraftWriter.Queue(Owner, text, Epoch);
        Draft = runtime.DraftWriter.WithPendingText(Owner, Epoch, Draft);
    }

    public void ChooseSync(string pair)
    {
        if (!NewChat || !Current) throw new SyncScopeChangedException();
        var changed = runtime.ChooseNewChatSync(Owner, pair);
        Draft = runtime.DraftWriter.WithPendingText(Owner, Epoch, changed);
    }

    // Mutations publish owner-only notifications. Read off the UI thread and merge
    // pending edits only when publishing the newest result back on the caller.
    public async Task<bool> RefreshAsync()
    {
        if (!Current) return false;
        var revision = ++request;
        var draft = await Task.Run(() => runtime.ReadComposerDraft(Owner));
        if (!Current || request != revision || draft.Revision < Draft.Revision) return false;
        Draft = runtime.DraftWriter.WithPendingText(Owner, Epoch, draft);
        return true;
    }

    public async Task<FrozenComposerInput> FreezeAsync()
    {
        if (!Current) throw new InvalidOperationException("Composer owner changed.");
        var selected = Draft.Attachments;
        var frozen = await runtime.DraftWriter.FreezeAsync(Owner, Epoch);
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
        return Task.Run(() => runtime.SendComposerInputAsync(input, conversation, configuration, token, committing, voice), token);
    }

    public async Task<string?> AfterAdmissionAsync(string conversation)
    {
        // Never move whatever the next New Chat editor happens to own. On the UI
        // context the last pending-text check and the durable owner transfer are one
        // operation with respect to keystrokes and navigation.
        if (!Current) return null;
        if (!NewChat) return Owner;
        while (Current && runtime.DraftWriter.PendingText(Owner, Epoch) != null)
            await runtime.DraftWriter.FreezeAsync(Owner, Epoch);
        if (!Current) return null;
        runtime.MoveComposerDraft(Owner, conversation);
        return conversation;
    }
}
