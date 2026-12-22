using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private static string DeliveryKey(string type) => type is "image" or "video" or "pdf" or "file"
        ? "attachmentAsFile_" + type : throw new ArgumentOutOfRangeException(nameof(type));

    public bool AttachmentAsFile(string type) =>
        !Settings.Read().Element.TryGetProperty(DeliveryKey(type), out var value) || value.ValueKind == JsonValueKind.True;

    public void ConfigureAttachmentAsFile(string type, bool asFile) =>
        Settings.Update(root => root[DeliveryKey(type)] = asFile);

    private bool CanLinkAttachments(string conversationId) =>
        ShellEnabled && LocalShellEnabled && ChatSwitch(conversationId, "shellEnabled");
}

public sealed partial class OpenAiChatConfiguration
{
    internal Func<bool>? LocalFilesAvailable { get; set; }
}

public static partial class OpenAiChatContext
{
    public static bool IsFileReference(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && Text(item, "type") is "file" or "image" or "pdf" or "video" &&
        Text(item, "storage") == "app_private" && Text(item, "originalUri").Length != 0 &&
        (!item.TryGetProperty("image_index", out var index) || index.ValueKind == JsonValueKind.Null) &&
        (!item.TryGetProperty("text_content", out var content) || content.ValueKind == JsonValueKind.Null) &&
        (!item.TryGetProperty("unavailable", out var missing) || missing.ValueKind != JsonValueKind.True);

    private static string AppendFileText(string text, JsonElement payload, OpenAiChatConfiguration configuration)
    {
        if (!payload.TryGetProperty("attachmentMeta", out var raw) || raw.ValueKind != JsonValueKind.String) return text;
        using var document = JsonDocument.Parse(raw.GetString()!);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return text;
        foreach (var item in items.EnumerateArray())
        {
            if (IsFileReference(item))
            {
                // Resolve after sync/import, so provider text never stores a sender-specific path.
                string path = Text(item, "originalUri");
                // Preserved Compact keeps ordinary attachment references but cannot execute tools.
                text += configuration.LocalFilesAvailable?.Invoke() == true &&
                    configuration.MediaRoot is { } root && SqliteConversationStore.IsManagedAttachment(path, root)
                    ? "\n\n--- File ---\n" + JsonSerializer.Serialize(new
                    {
                        server = LocalShellTools.ServerName, name = Path.GetFileName(Text(item, "file_name")), path
                    })
                    : "\n\n[Attachment unavailable]";
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object || Text(item, "type") != "file" ||
                Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime" ||
                item.TryGetProperty("unavailable", out var missing) && missing.ValueKind == JsonValueKind.True ||
                !item.TryGetProperty("text_content", out var content) || content.ValueKind != JsonValueKind.String) continue;
            string label = Text(item, "file_name");
            text += "\n\n--- File: " + (label.Length == 0 ? "file" : label) + " ---\n" + content.GetString();
        }
        return text;
    }
}
