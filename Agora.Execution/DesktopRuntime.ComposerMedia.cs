using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public void SelectComposerPdfPages(string owner, string id, IReadOnlyList<int> pages)
    {
        if (pages.Count == 0 || pages.Distinct().Count() != pages.Count) throw new ArgumentException("Choose distinct PDF pages.");
        Store.UpdateComposerDraft(owner, current => current with { Attachments = current.Attachments.Select(item =>
        {
            if (item.Id != id) return item;
            if (item.Type != "pdf" || item.State != "selecting" || item.Previews is not { } previews ||
                item.PageCount != previews.Count || pages.Any(page => page < 0 || page >= previews.Count))
                throw new InvalidOperationException("PDF selection is not ready.");
            var selected = pages.Order().ToArray();
            return item with { State = "ready", SelectedPages = selected, Artifacts = selected.Select(page => previews[page]).ToArray(), Path = previews[selected[0]] };
        }).ToArray() });
        NotifyDraft(owner);
    }

    public async Task SelectComposerVideoFramesAsync(string owner, string id, int frameCount, long intervalMs, CancellationToken token = default)
    {
        if (frameCount < 2 || intervalMs < 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        Task? inspection;
        lock (draftImportsGate) draftImports.TryGetValue(id, out inspection);
        if (inspection is not null) await inspection.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        lock (draftImportsGate)
        {
            var draft = Store.UpdateComposerDraft(owner, current => current with { Attachments = current.Attachments.Select(item =>
            {
                if (item.Id != id) return item;
                if (item.Type != "video" || item.State != "selecting" || item.DurationMs is not > 0)
                    throw new InvalidOperationException("Video selection is not ready.");
                return item with { State = "processing", Error = null, FrameCount = frameCount, IntervalMs = intervalMs };
            }).ToArray() });
            var selected = draft.Attachments.SingleOrDefault(item => item.Id == id);
            if (selected is not null) StartDraftImage(owner, selected);
        }
        NotifyDraft(owner);
    }
}
