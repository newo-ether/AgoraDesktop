using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // Imports from the local composer and remote input use the same bounds,
    // conversion policy and provider metadata. Neither owns the other's draft.
    private static async Task CopyDraftSourceAsync(Stream input, string staged, CancellationToken token)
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
    }

    private async Task<DraftAttachment> PrepareDraftSourceAsync(DraftAttachment item, CancellationToken token)
    {
        if (item.Type is "pdf" or "video")
            return await NativeDraftMediaProcessor.PrepareAsync(item, token,
                ModelImagePolicy.From(Settings.Read().Element)).ConfigureAwait(false);
        if (item.Type == "file")
        {
            using var reader = new StreamReader(item.StagedPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = new StringBuilder();
            var buffer = new char[8192];
            while (text.Length < 500_000)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 500_000 - text.Length)),
                    token).ConfigureAwait(false);
                if (count == 0) break;
                text.Append(buffer, 0, count);
            }
            return item with { Path = item.StagedPath, Text = text.ToString(), State = "ready", Error = null };
        }
        var prepare = imagePreparer ?? throw new InvalidOperationException("Image import is not configured.");
        var prepared = await prepare(item.StagedPath, Path.GetDirectoryName(item.StagedPath)!, token).ConfigureAwait(false);
        return item with { Path = prepared.Path, State = "ready", Error = null };
    }

    private (JsonArray Images, JsonArray Metadata) ComposerAttachmentPayload(
        string conversationId, OpenAiChatConfiguration configuration, IEnumerable<DraftAttachment> ready)
    {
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
        return (images, metadata);
    }
}
