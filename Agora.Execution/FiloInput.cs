using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// A remote draft must retain its temporary sources through durable admission.
// Every exit from the send, including an installation revocation, releases them.
internal sealed class FiloInput(string root, SqliteConversationStore store, ComposerImports imports,
    Func<string, bool> asFile, Func<string, bool> canLink) : IDisposable
{
    private readonly List<string> staged = [];

    public void Dispose() => store.EndRemotePreparation(staged);

    internal async Task<JsonObjectPayload> PrepareAsync(string conversationId, OpenAiChatConfiguration config,
        FiloUploads? files, string text, CancellationToken token)
    {
        var input = new JsonObject { ["text"] = text };
        if (files is not null)
        {
            var ready = new List<DraftAttachment>();
            foreach (var (name, content) in files.Files)
            {
                var type = NativeDraftMediaProcessor.FileType(name);
                bool link = !config.ToolsDisabled && asFile(type) && canLink(conversationId);
                var id = Guid.NewGuid().ToString("N");
                var directory = Path.Combine(root, "media", "drafts", id);
                Directory.CreateDirectory(directory);
                var source = Path.Combine(directory, "source" + Path.GetExtension(name));
                store.BeginDraftPreparation(source);
                staged.Add(source);
                await ComposerImports.CopySourceAsync(content, source, token).ConfigureAwait(false);
                var item = new DraftAttachment(id, name, source, link ? source : null,
                    link ? "ready" : "processing", Type: type, AsFile: link);
                if (!link) item = await imports.PrepareAsync(item, token).ConfigureAwait(false);
                if (item is { State: "selecting", Type: "pdf", Previews: { Count: > 0 } pages })
                    item = item with { State = "ready", Artifacts = pages, SelectedPages = Enumerable.Range(0, pages.Count).ToArray() };
                if (item is { State: "selecting", Type: "video", DurationMs: > 0 })
                {
                    var ms = item.DurationMs.Value;
                    var count = NativeDraftMediaProcessor.DefaultFrameCount(ms);
                    item = await imports.PrepareAsync(item with { FrameCount = count, IntervalMs = ms / count }, token).ConfigureAwait(false);
                }
                if (item.State != "ready" || item.Path == null) throw new InvalidDataException();
                ready.Add(item);
            }
            var (images, metadata) = ComposerAttachments.Build(conversationId, config, ready, canLink, root);
            input["images"] = images;
            input["attachmentMeta"] = new JsonObject { ["items"] = metadata }.ToJsonString();
        }
        return new JsonObjectPayload(input.ToJsonString());
    }
}
