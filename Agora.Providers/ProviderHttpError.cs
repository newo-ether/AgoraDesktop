using System.Text.Json;

namespace Agora.Providers;

public static class ProviderHttpError
{
    public static ProviderFailure Parse(int status, string? body)
    {
        var text = body?.Trim() ?? "";
        if (text.Length == 0) return new(ProviderFailureKind.Api, $"HTTP {status}", status);
        try
        {
            using var document = JsonDocument.Parse(text);
            text = Detail(document.RootElement) ?? text;
        }
        catch (JsonException) { }
        return new(ProviderFailureKind.Api, text.Length <= 4096 ? text : text[..4096], status);
    }

    private static string? Detail(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return Nonblank(value.GetString());
        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            return value.GetRawText();
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (value.TryGetProperty("error", out var error) && Detail(error) is { } nested) return nested;
        foreach (var name in new[] { "message", "detail", "error_description", "description" })
            if (value.TryGetProperty(name, out var field) && Detail(field) is { } detail) return detail;
        return null;
    }

    private static string? Nonblank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
