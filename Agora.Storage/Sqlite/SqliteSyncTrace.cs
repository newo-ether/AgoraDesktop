using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private static readonly HashSet<string> TraceCounts =
    [
        "inputTokenCount", "cachedInputTokenCount", "cacheWriteInputTokenCount",
        "uncachedInputTokenCount", "outputTokenCount", "reasoningTokenCount"
    ];

    private static string? PriorDetail(string? wire)
    {
        if (wire == null || !wire.Contains("TokenCount", StringComparison.Ordinal) &&
            !wire.Contains("generationDurationMs", StringComparison.Ordinal) &&
            !wire.Contains("toolTarget", StringComparison.Ordinal)) return wire;
        var body = ReadDetail(wire);
        bool extended = body.Remove("generationDurationMs");
        foreach (string key in TraceCounts) extended |= body.Remove(key);
        if (body["segments"] is JsonArray segments)
            foreach (var item in segments)
                if (item is JsonObject segment) extended |= segment.Remove("toolTarget");
        return !extended ? wire : body.Count == 0 ? null : body.ToJsonString();
    }

    // Add-only migration: a richer fact must reproduce the exact previous
    // representation. Never choose between two different unfiltered results.
    private static bool CanEnrichTrace(SyncMessage prior, SyncMessage raw, bool call)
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

    private bool UsePublishedTrace(SqliteTransaction tx, StoredMessage row, bool call, ref SyncMessage fact,
        ref string? detail, byte[] commitment, (string Wire, byte[] Seal) saved, bool allowUpgrade)
    {
        var raw = fact with { Detail = detail };
        var baseline = PriorDetail(saved.Wire) == saved.Wire ? PriorDetail(detail) : detail;
        if (!MatchesTrace(tx, row, call, ref fact, baseline, commitment, saved.Seal)) return false;
        if (allowUpgrade && (fact.Text != raw.Text || saved.Wire != detail) &&
            CanEnrichTrace(fact with { Detail = saved.Wire }, raw, call))
        {
            UpgradeDetail(tx, raw, detail);
            fact = raw with { Detail = null };
        }
        else detail = allowUpgrade ? saved.Wire : PriorDetail(saved.Wire);
        return true;
    }

    // Patching an array with SQLite json_patch would replace every segment,
    // stripping local-only metadata even from untouched fields. Keep that data
    // local and only overlay verified fields at their exact original index.
    private JsonObject EnrichLocalTrace(SqliteTransaction tx, string id, string local, JsonObject projected)
    {
        using var cmd = Command(tx, "SELECT payload FROM messages WHERE conversation_id=$c AND id=$id",
            ("$c", id), ("$id", local));
        if (cmd.ExecuteScalar() is not string json) throw new InvalidDataException("Missing trace to enrich.");
        var original = JsonNode.Parse(json)!.AsObject();
        bool embedded = original["attachmentMeta"] is JsonValue && projected["attachmentMeta"] != null;
        bool legacy = original["segments"] == null && original["toolCallJson"] is JsonValue && projected["segments"] != null;
        if (embedded) original["attachmentMeta"] = JsonNode.Parse(original["attachmentMeta"]!.GetValue<string>());
        if (legacy) original["segments"] = JsonNode.Parse(original["toolCallJson"]!.GetValue<string>());
        Merge(original, projected);
        if (embedded) original["attachmentMeta"] = original["attachmentMeta"]?.ToJsonString();
        if (legacy)
        {
            original["toolCallJson"] = original["segments"]?.ToJsonString();
            original.Remove("segments");
        }
        return original;

        static void Merge(JsonObject target, JsonObject fields)
        {
            foreach (var (key, value) in fields)
            {
                if (target[key] is JsonObject obj && value is JsonObject source) Merge(obj, source);
                else if (target[key] is JsonArray array && value is JsonArray incoming && array.Count == incoming.Count)
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonObject item && incoming[i] is JsonObject next) Merge(item, next);
                        else array[i] = incoming[i]?.DeepClone();
                    }
                else target[key] = value?.DeepClone();
            }
        }
    }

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
            if (sameFact) return true;
            fact = fact with { Text = "[redacted]" };
            return Commitment(fact).AsSpan().SequenceEqual(published);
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
