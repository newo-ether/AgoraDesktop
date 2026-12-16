using System.Text.Json;

namespace Agora.Execution;

public static partial class OpenAiChatContext
{
    private static string AppendFileText(string text, JsonElement payload)
    {
        if (!payload.TryGetProperty("attachmentMeta", out var raw) || raw.ValueKind != JsonValueKind.String) return text;
        using var document = JsonDocument.Parse(raw.GetString()!);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return text;
        foreach (var item in items.EnumerateArray())
        {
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
