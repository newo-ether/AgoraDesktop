using static Agora.Storage.SyncMessageDetails;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Runtime.Sync;

namespace Agora.Storage;

internal static class SyncTraceCompatibility
{
    // Add-only migration: a richer fact must reproduce the exact previous
    // representation. Never choose between two different unfiltered results.
    internal static bool CanEnrichTrace(SyncMessage prior, SyncMessage raw, bool call)
    {
        try { return MatchesPriorTrace(prior, raw, call); }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        { throw new InvalidDataException("Invalid trace projection.", e); }
    }

    private static bool MatchesPriorTrace(SyncMessage prior, SyncMessage raw, bool call)
    {
        if ((prior with { Text = raw.Text, Detail = raw.Detail }) != raw) return false;
        var stripped = PriorDetail(raw.Detail);
        if (prior.Text != raw.Text)
        {
            string? kind = stripped == null ? null : ReadDetail(stripped)["kind"]?.GetValue<string>();
            if (prior.Text != "[redacted]" || !LegacyFiltered(raw.Text) ||
                !(call && raw.Role == 1 || kind is "tool" or "result")) return false;
        }
        static bool Equivalent(string? a, string? b) => a == b || a != null && b != null &&
            JsonNode.DeepEquals(ReadDetail(a), ReadDetail(b));
        if (prior.Text == raw.Text && Equivalent(prior.Detail, raw.Detail)) return false;
        return Equivalent(prior.Detail, stripped) || Equivalent(prior.Detail, LegacyDetail(stripped));
    }

    // Only for recognizing the local projection published by 1.0.0. New history
    // always uses the original trace. Never infer identity from similar messages.
    private static readonly Regex LegacySensitiveValue = new(
        """(?i)(?:\b[a-z]:[\\/]|\\\\|file:|content://|(?:^|[\s"'=:])/(?:[^/]|$)|\bbearer\s+|\bsk-[\w-]{8,}|\b(?:authorization|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|password|passwd|cookie|secret|credential|private[_ -]?key|token)["']?\s*[:=]|-----BEGIN [A-Z ]*PRIVATE KEY)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    internal static bool LegacyFiltered(string value)
    {
        try { return LegacySensitiveValue.IsMatch(value); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    internal static bool HasTracePlaceholder(string text, string? detail) =>
        text == "[redacted]" || detail?.Contains("\"[redacted]\"") == true || detail?.Contains("\"{}\"") == true;

    internal static string? LegacyDetail(string? detail)
    {
        if (detail == null) return null;
        var body = ReadDetail(detail);
        static void Filter(JsonNode? item, string key, string replacement = "[redacted]")
        {
            if (item?[key] is JsonValue value && LegacyFiltered(value.GetValue<string>())) item[key] = replacement;
        }
        static void Artifacts(JsonNode? list)
        {
            if (list is JsonArray images)
                foreach (var image in images) Filter(image, "mimeType");
        }
        Filter(body, "thoughts");
        Filter(body, "thoughtTitle");
        if (body["segments"] is JsonArray segments)
            foreach (var item in segments)
            {
                if (item?["type"]?.GetValue<string>() is "tool" or "thought" or "error") Filter(item, "content");
                foreach (string key in new[] { "toolName", "toolDisplayName", "toolCallId", "toolResultText",
                    "toolResult", "toolTranscription", "errorCode" }) Filter(item, key);
                Filter(item, "toolArgs", "{}");
                Filter(item, "toolStructuredResult", "{}");
                Artifacts(item?["toolImages"]);
            }
        if (body["attachmentMeta"]?["items"] is JsonArray attachments)
            foreach (var item in attachments)
            {
                Filter(item, "transcription");
                Filter(item, "mime_type");
                Filter(item, "file_name");
                Artifacts(item?["imageArtifacts"]);
            }
        return body.ToJsonString();
    }
}
