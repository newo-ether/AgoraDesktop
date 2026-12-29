using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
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
