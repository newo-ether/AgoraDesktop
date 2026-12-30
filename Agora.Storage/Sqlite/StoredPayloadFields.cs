using System.Text.Json;

namespace Agora.Storage;

internal static class StoredPayloadFields
{
    internal static string? StringField(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var value) ? value.GetString() : null;

    internal static bool ProtocolResult(StoredMessage row)
    {
        var data = row.Payload.Element;
        return row.Role == StoredMessageRole.User && row.ParentId != null &&
            data.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
            segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty("type", out var type) && type.ToString() == "tool" &&
                s.TryGetProperty("toolResult", out var result) && result.ValueKind == JsonValueKind.String);
    }
}
