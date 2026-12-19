using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

// Android GenerationErrorPresentation.kt: persisted error text normalization shared by the
// native terminal bars and the browser. Display copy stays in ToolStrings for every locale.
public static class GenerationErrorText
{
    public const string LocalContextCapacityErrorCode = "local_context_capacity";

    private static readonly Regex PersistedNetworkError = new(
        @"^Network error \((-?\d+)\):\s*(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PersistedNetworkDetail = new(
        @"^Network error:\s*(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OpaqueIdentifier = new(
        @"\A[A-Za-z0-9.-]+(?:_[A-Za-z0-9.-]+)+\z",
        RegexOptions.CultureInvariant);

    private enum KnownDetail
    {
        ConnectionClosed,
        ConnectionRefused,
        ConnectionReset,
        UnknownHost,
        TlsFailure
    }

    private static KnownDetail? Known(string detail)
    {
        string normalized = detail.Trim().TrimEnd('.').ToLowerInvariant();
        return normalized switch
        {
            "connection closed" or "required settings preface not received" or
                "closed connection" or "connection was closed" => KnownDetail.ConnectionClosed,
            "connection refused" or "failed to connect" => KnownDetail.ConnectionRefused,
            "connection reset" or "connection reset by peer" => KnownDetail.ConnectionReset,
            "unknown host" or "unable to resolve host" => KnownDetail.UnknownHost,
            "tls failure" or "tls handshake failed" or "ssl handshake failed" => KnownDetail.TlsFailure,
            _ => null
        };
    }

    private static string Key(KnownDetail detail) => detail switch
    {
        KnownDetail.ConnectionClosed => "generation_error_connection_closed",
        KnownDetail.ConnectionRefused => "generation_error_connection_refused",
        KnownDetail.ConnectionReset => "generation_error_connection_reset",
        KnownDetail.UnknownHost => "generation_error_unknown_host",
        _ => "generation_error_tls_failure"
    };

    public static string Normalize(string language, string rawText)
    {
        string trimmed = rawText.Trim();
        if (Known(trimmed) is { } known) return ToolStrings.Get(language, Key(known));

        var network = PersistedNetworkError.Match(trimmed);
        if (network.Success)
        {
            int statusCode = int.TryParse(network.Groups[1].Value, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
            string detail = network.Groups[2].Value.Trim();
            if (Known(detail) is { } knownDetail)
                return ToolStrings.Get(language, Key(knownDetail));
            return statusCode <= 0
                ? ToolStrings.Get(language, "generation_error_network", NormalizeDetailForDisplay(detail))
                : ToolStrings.Get(language, "generation_error_network_http", statusCode, NormalizeDetailForDisplay(detail));
        }

        var networkDetail = PersistedNetworkDetail.Match(trimmed);
        if (networkDetail.Success)
        {
            string detail = networkDetail.Groups[1].Value.Trim();
            if (Known(detail) is { } knownDetail)
                return ToolStrings.Get(language, Key(knownDetail));
            return ToolStrings.Get(language, "generation_error_network", NormalizeDetailForDisplay(detail));
        }

        if (string.Equals(trimmed, "Authentication failed. Please check your API key.", StringComparison.OrdinalIgnoreCase))
            return ToolStrings.Get(language, "generation_error_authentication");
        if (string.Equals(trimmed, "Rate limit exceeded. Please wait and try again.", StringComparison.OrdinalIgnoreCase))
            return ToolStrings.Get(language, "generation_error_rate_limit");
        if (string.Equals(trimmed, "Generation cancelled.", StringComparison.OrdinalIgnoreCase))
            return ToolStrings.Get(language, "generation_error_cancelled");
        if (string.Equals(trimmed, "Request timed out.", StringComparison.OrdinalIgnoreCase))
            return ToolStrings.Get(language, "generation_error_timeout");
        if (string.Equals(trimmed, "An unexpected error occurred.", StringComparison.OrdinalIgnoreCase))
            return ToolStrings.Get(language, "generation_error_unexpected");
        if (trimmed.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
            return NormalizeDetailForDisplay(trimmed[(trimmed.IndexOf(':') + 1)..].Trim());
        return NormalizeDetailForDisplay(trimmed);
    }

    private static string NormalizeDetailForDisplay(string detail) =>
        NormalizeDetail(ExtractStructuredProviderHttpErrorMessage(detail) ?? detail);

    public static string NormalizeDetail(string detail)
    {
        string trimmed = detail.Trim();
        if (trimmed.Length == 0 || IsOpaqueDetail(trimmed)) return trimmed;
        int firstLetter = -1;
        for (int index = 0; index < trimmed.Length; index++)
            if (char.IsLetter(trimmed[index])) { firstLetter = index; break; }
        if (firstLetter < 0 || !char.IsLower(trimmed[firstLetter])) return trimmed;
        return string.Concat(trimmed.AsSpan(0, firstLetter), char.ToUpperInvariant(trimmed[firstLetter]).ToString(),
            trimmed.AsSpan(firstLetter + 1));
    }

    private static bool IsOpaqueDetail(string detail)
    {
        string lower = detail.ToLowerInvariant();
        int colon = detail.IndexOf(':');
        string beforeColon = colon < 0 ? "" : detail[..colon];
        return detail[0] == '{' ||
            detail[0] == '[' ||
            lower.StartsWith("http://", StringComparison.Ordinal) ||
            lower.StartsWith("https://", StringComparison.Ordinal) ||
            lower.StartsWith("java.", StringComparison.Ordinal) ||
            lower.StartsWith("kotlin.", StringComparison.Ordinal) ||
            detail.Contains('\n') ||
            OpaqueIdentifier.IsMatch(detail) ||
            OpaqueIdentifier.IsMatch(beforeColon);
    }

    // ProviderHttpError.kt: extractStructuredProviderHttpErrorMessage
    public static string? ExtractStructuredProviderHttpErrorMessage(string rawBody)
    {
        string trimmed = rawBody.Trim();
        if (trimmed.Length == 0) return null;
        JsonDocument document;
        try { document = JsonDocument.Parse(trimmed); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                JsonElement? nested = root.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.Object ? error : null;
                string? message = (nested is { } errorObject ? FirstErrorMessage(errorObject) : null)
                    ?? (root.TryGetProperty("error", out var errorValue)
                        ? NonBlankPrimitive(errorValue) : null)
                    ?? FirstErrorMessage(root);
                return message;
            }
            if (root.ValueKind is JsonValueKind.String or JsonValueKind.Number or
                JsonValueKind.True or JsonValueKind.False)
                return NonBlankPrimitive(root);
            return null;
        }
    }

    private static string? FirstErrorMessage(JsonElement obj)
    {
        foreach (string key in new[] { "message", "detail", "reason", "error_description" })
            if (obj.TryGetProperty(key, out var value) && NonBlankPrimitive(value) is { } message)
                return message;
        return null;
    }

    private static string? NonBlankPrimitive(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or
            JsonValueKind.Object or JsonValueKind.Array) return null;
        string content = value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : value.GetRawText();
        content = content.Trim();
        return content.Length == 0 ? null : content;
    }
}
