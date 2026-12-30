using System.Text.Json;

namespace Agora.Execution;

internal static class WebBrowserJson
{
    internal static JsonElement Value(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;
    internal static string? Text(JsonElement data, string key) =>
        Value(data, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    internal static long Number(JsonElement data, string key) =>
        Value(data, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) ? number : 0;
    internal static bool Flag(JsonElement data, string key) => Value(data, key).GetBoolean();
}
