using System.Text.Json;

namespace AgoraDesktop;

internal static class MessageFields
{
    internal static string StringValue(JsonElement value, string name, string fallback = "") =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? fallback : fallback;
}
