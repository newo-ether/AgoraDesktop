using Agora.Storage;

namespace Agora.Execution;

// Every edit, including a continuation after video inspection, rechecks its
// original draft generation and attachment identity inside the store write gate.
internal sealed record ComposerAttachmentTarget(string Owner, long Epoch, string Id,
    ComposerSession? Editor = null, DraftAttachment? Expected = null)
{
    internal ComposerDraft? Apply(SqliteConversationStore store, Func<DraftAttachment, DraftAttachment?> edit,
        CancellationToken token = default, bool removing = false)
    {
        bool changed = false;
        var result = store.TryUpdateComposerDraft(Owner, Epoch, draft =>
        {
            token.ThrowIfCancellationRequested();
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

    public void RetryComposerImage(string owner, string id) => RetryComposerImage(AttachmentTarget(owner, id));
    public void RemoveComposerImage(string owner, string id) => RemoveComposerImage(AttachmentTarget(owner, id));

    internal void RetryComposerImage(ComposerAttachmentTarget target)
    {
        // An import may succeed while the client fails to decode its preview.
        var draft = target.Apply(Store, item => item.State is "failed" or "ready"
            ? item with { State = "processing", Error = null } : item);
        if (draft == null) return;
        NotifyDraft(target.Owner);
        StartDraftImage(target.Owner, draft.Attachments.Single(item => item.Id == target.Id), target.Epoch);
    }

    internal void RemoveComposerImage(ComposerAttachmentTarget target)
    {
        if (target.Apply(Store, _ => null, removing: true) != null) NotifyDraft(target.Owner);
    }

    public void SelectComposerPdfPages(string owner, string id, IReadOnlyList<int> pages) =>
        SelectComposerPdfPages(AttachmentTarget(owner, id), pages);

    internal bool SelectComposerPdfPages(ComposerAttachmentTarget target, IReadOnlyList<int> pages)
    {
        if (pages.Count == 0 || pages.Distinct().Count() != pages.Count) throw new ArgumentException("Choose distinct PDF pages.");
        var draft = target.Apply(Store, item =>
        {
            if (item.Type != "pdf" || item.State != "selecting" || item.Previews is not { } previews ||
                item.PageCount != previews.Count || pages.Any(page => page < 0 || page >= previews.Count))
                throw new InvalidOperationException("PDF selection is not ready.");
            var selected = pages.Order().ToArray();
            return item with { State = "ready", SelectedPages = selected, Artifacts = selected.Select(page => previews[page]).ToArray(), Path = previews[selected[0]] };
        });
        if (draft == null) return false;
        NotifyDraft(target.Owner);
        return true;
    }

    public Task SelectComposerVideoFramesAsync(string owner, string id, int frameCount, long intervalMs, CancellationToken token = default) =>
        SelectComposerVideoFramesAsync(AttachmentTarget(owner, id), frameCount, intervalMs, token);

    internal async Task<bool> SelectComposerVideoFramesAsync(ComposerAttachmentTarget target,
        int frameCount, long intervalMs, CancellationToken token = default)
    {
        if (frameCount < 2 || intervalMs < 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        token.ThrowIfCancellationRequested();
        var source = target.Expected ?? ReadComposerDraft(target.Owner).Attachments.SingleOrDefault(item => item.Id == target.Id);
        if (source == null) return false;
        Task? inspection;
        var key = new DraftImport(target.Owner, target.Epoch, target.Id, source.StagedPath);
        lock (draftImportsGate) draftImports.TryGetValue(key, out inspection);
        if (inspection is not null) await inspection.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        lock (draftImportsGate)
        {
            var draft = target.Apply(Store, item =>
            {
                if (item.StagedPath != source.StagedPath) return item;
                if (item.Type != "video" || item.State != "selecting" || item.DurationMs is not > 0)
                    throw new InvalidOperationException("Video selection is not ready.");
                return item with { State = "processing", Error = null, FrameCount = frameCount, IntervalMs = intervalMs };
            }, token);
            if (draft == null) return false;
            StartDraftImage(target.Owner, draft.Attachments.Single(item => item.Id == target.Id), target.Epoch);
        }
        NotifyDraft(target.Owner);
        return true;
    }
}
