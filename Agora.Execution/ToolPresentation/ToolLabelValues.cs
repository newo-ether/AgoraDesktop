using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

internal static class ToolLabelValues
{
    internal static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) ? v : default;
    internal static string? Primitive(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Decoded(value),
        JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.GetRawText(),
        _ => null
    };
    // A streamed JSON string can end after the first half of a surrogate pair.
    // JsonElement.Parse accepts that token, but GetString then rejects it.
    internal static string? Decoded(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    internal static string? Text(JsonElement obj, string key) => Primitive(Field(obj, key));
    internal static string? Payload(JsonElement obj, string key) => Field(obj, key) is
        { ValueKind: JsonValueKind.Object or JsonValueKind.Array } value ? value.GetRawText() : Text(obj, key);
    internal static int? Int(JsonElement obj, string key) => int.TryParse(Text(obj, key), out var n) ? n : null;
    internal static int? Size(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } list ? list.GetArrayLength() : null;
    internal static string? NotBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    internal static JsonElement Parse(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return default;
        try { return JsonElement.Parse(source); }
        catch (JsonException) { return default; }
        catch (ArgumentException) { return default; }
    }

    internal static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = Regex.Replace(text, @"\s+", " ").Trim();
        if (value.Length <= 120) return value;
        return value[..(char.IsHighSurrogate(value[118]) ? 118 : 119)] + "…";
    }
}
