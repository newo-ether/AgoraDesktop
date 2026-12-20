using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Only for recognizing the local projection published by 1.0.0. New history
    // always uses the original trace. Never infer identity from similar messages.
    private static readonly Regex LegacySensitiveValue = new(
        """(?i)(?:\b[a-z]:[\\/]|\\\\|file:|content://|(?:^|[\s"'=:])/(?:[^/]|$)|\bbearer\s+|\bsk-[\w-]{8,}|\b(?:authorization|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|password|passwd|cookie|secret|credential|private[_ -]?key|token)["']?\s*[:=]|-----BEGIN [A-Z ]*PRIVATE KEY)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    private static bool LegacyFiltered(string value)
    {
        try { return LegacySensitiveValue.IsMatch(value); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    private static bool HasTracePlaceholder(string text, string? detail) =>
        text == "[redacted]" || detail?.Contains("\"[redacted]\"") == true || detail?.Contains("\"{}\"") == true;

    // Local only. Pin the unfiltered values so a later change from one sensitive
    // value to another cannot be mistaken for the same old placeholder.
    private static byte[] TraceSeal(string text, string? detail) => Commitment(new { Trace = 1, text, detail });

    private bool MatchesTrace(SqliteTransaction tx, StoredMessage row, bool hasResult, ref SyncMessage fact,
        string? detail, byte[] published, byte[] saved)
    {
        bool sameDetail = Commitment(detail).AsSpan().SequenceEqual(saved);
        bool sameFact = Commitment(fact).AsSpan().SequenceEqual(published);
        if (sameDetail && sameFact && !HasTracePlaceholder(fact.Text, detail)) return true;

        var local = TraceSeal(fact.Text, detail);
        if (local.AsSpan().SequenceEqual(saved))
        {
            // Bind still checks all immutable fields against the original fact.
            if (!sameFact) fact = fact with { Text = "[redacted]" };
            return true;
        }

        var original = fact;
        if (!sameDetail || !sameFact)
        {
            bool call = row.Role == StoredMessageRole.Model && hasResult && !row.Payload.Element.TryGetProperty("syncHistory", out _);
            if ((call || row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                row.Id.StartsWith("result_", StringComparison.Ordinal) || ProtocolResult(row)) && LegacyFiltered(fact.Text))
                original = fact with { Text = "[redacted]" };
            if (!Commitment(original).AsSpan().SequenceEqual(published) ||
                !Commitment(LegacyDetail(detail)).AsSpan().SequenceEqual(saved)) return false;
        }
        Execute(tx, "UPDATE sync_details SET commitment=$seal WHERE portable=$id", ("$seal", local), ("$id", fact.Id));
        fact = original;
        return true;
    }

    private static string? LegacyDetail(string? detail)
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
