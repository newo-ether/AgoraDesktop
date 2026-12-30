using System.Text.Json;

namespace Agora.Execution;

internal static class ToolDetailValues
{
    internal static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    internal static string? Option(JsonElement element, string name) => NonBlank(Text(element, name))?.Trim().ToLowerInvariant();
    internal static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    internal static string? Text(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    internal static bool Flag(JsonElement element, string name) =>
        Field(element, name).ValueKind == JsonValueKind.True || Text(element, name) == "true";
    internal static int? Integer(JsonElement element, string name) =>
        int.TryParse(Field(element, name).ToString(), out var n) ? n : null;
    internal static IEnumerable<JsonElement> ArrayItems(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : [];
    internal static JsonElement Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return default;
        try { return JsonSerializer.Deserialize<JsonElement>(raw); }
        catch (JsonException) { return default; }
    }

    internal static string? Without(JsonElement args, params string[] properties)
    {
        var values = new Dictionary<string, JsonElement>();
        foreach (var field in args.EnumerateObject())
            if (!properties.Contains(field.Name)) values[field.Name] = field.Value;
        return values.Count == 0 ? null : JsonSerializer.Serialize(values);
    }

    internal sealed record FilePath(string Name, string? Directory);

    // A chat can carry paths from either OS. Do not resolve them on this host.
    internal static FilePath SplitPath(string value, string? root = null)
    {
        var trimmed = value.TrimEnd('/', '\\');
        if (trimmed.Length == 0) trimmed = value;
        int slash = trimmed.LastIndexOfAny(['/', '\\']);
        if (slash < 0) return new(trimmed, null);
        var directory = trimmed[..Math.Max(slash, 1)];
        if (directory.Length == 2 && directory[1] == ':') directory += trimmed[slash];
        var name = trimmed[(slash + 1)..];
        var prefix = root?.TrimEnd('/', '\\');
        if (!string.IsNullOrEmpty(prefix) && directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = directory[prefix.Length..];
            if (rest.Length == 0) return new(name, null);
            if (rest[0] is '/' or '\\') directory = rest[1..];
        }
        return new(name, directory);
    }
}
