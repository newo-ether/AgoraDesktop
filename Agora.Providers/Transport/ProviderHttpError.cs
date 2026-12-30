using System.Text.Json;

namespace Agora.Providers;

public static class ProviderHttpError
{
    public static ProviderFailure Parse(int status, string? body)
    {
        var text = body?.Trim() ?? "";
        if (text.Length == 0) return new(ProviderFailureKind.Api, $"HTTP {status}", status);
        bool permanent = false;
        try
        {
            using var document = JsonDocument.Parse(text);
            permanent = HasPermanentField(document.RootElement);
            text = Detail(document.RootElement) ?? text;
        }
        catch (JsonException) { }
        return new(ProviderFailureKind.Api, text.Length <= 4096 ? text : text[..4096], status)
            { Permanent = permanent || ProviderRetryPolicy.IsPermanent(text) };
    }

    private static bool HasPermanentField(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name == "error" && HasPermanentField(field.Value)) return true;
            if (field.Name is "code" or "type" or "message" &&
                (ProviderRetryPolicy.IsPermanent(field.Value.ToString()) ||
                 field.Name != "message" && field.Value.ToString() is "400" or "401" or "403" or "404" or "422"))
                return true;
        }
        return false;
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
