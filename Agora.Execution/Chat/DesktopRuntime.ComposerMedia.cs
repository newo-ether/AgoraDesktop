using Agora.Storage;

namespace Agora.Execution;

// Every edit, including a continuation after video inspection, rechecks its
// original draft generation and attachment identity inside the store write gate.
internal sealed record ComposerAttachmentTarget(string Owner, long Epoch, string Id,
    ComposerSession? Editor = null, DraftAttachment? Expected = null, CancellationToken Lifetime = default)
{
    internal ComposerDraft? Apply(SqliteConversationStore store, Func<DraftAttachment, DraftAttachment?> edit,
        CancellationToken token = default, bool removing = false)
    {
        bool changed = false;
        var result = store.TryUpdateComposerDraft(Owner, Epoch, draft =>
        {
            token.ThrowIfCancellationRequested();
            Lifetime.ThrowIfCancellationRequested();
            if (Editor is { Current: false }) return draft;
            var items = draft.Attachments;
            int index = 0;
            while (index < items.Count && items[index].Id != Id) index++;
            if (index == items.Count) return draft;
            var item = items[index];
            // A remove click on an importing tile remains valid while its
            // result is waiting to render. Selection dialogs stay exact.
            if (Expected != null && !(removing
                ? Expected.AcceptsPreparation(item, allowFailure: true)
                : Expected.SameVersion(item))) return draft;
            var replacement = edit(item);
            if (ReferenceEquals(replacement, item)) return draft;
            var updated = items.ToList();
            if (replacement == null) updated.RemoveAt(index);
            else updated[index] = replacement;
            changed = true;
            return draft with { Attachments = updated };
        });
        return changed ? result : null;
    }
}

public sealed partial class DesktopRuntime
{
    private ComposerAttachmentTarget AttachmentTarget(string owner, string id) =>
        new(owner, Store.CaptureDraftEpoch(owner), id);

    public void RetryComposerImage(string owner, string id) => Imports.Retry(AttachmentTarget(owner, id));

    public void RemoveComposerImage(string owner, string id) => Imports.Remove(AttachmentTarget(owner, id));

    public void SelectComposerPdfPages(string owner, string id, IReadOnlyList<int> pages) =>
        Imports.SelectPdf(AttachmentTarget(owner, id), pages);

    public Task SelectComposerVideoFramesAsync(string owner, string id, int frameCount, long intervalMs, CancellationToken token = default) =>
        Imports.SelectVideoAsync(AttachmentTarget(owner, id), frameCount, intervalMs, token);
}
