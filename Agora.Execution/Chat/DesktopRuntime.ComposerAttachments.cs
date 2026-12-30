using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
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
