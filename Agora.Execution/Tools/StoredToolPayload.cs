using System.Text.Json;
using System.Text.Json.Serialization;
using Agora.Storage;

namespace Agora.Execution;

internal static class StoredToolPayload
{
    internal static readonly JsonSerializerOptions ToolJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string? Field(StoredConversation chat, string key) =>
        chat.Payload.Element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
