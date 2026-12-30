using System.Text.Json;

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
