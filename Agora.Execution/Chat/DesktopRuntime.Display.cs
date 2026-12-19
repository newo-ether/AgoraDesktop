using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public static bool IsVisibleMessage(StoredMessage row) => !ProtocolRow(row);

    // Android stores a compact reference on the visible assistant answer. Never use
    // these presentation copies as a write target, provider input or a sync snapshot.
    public static StoredMessage ResolveDisplayMessage(DurableGraphSnapshot graph, StoredMessage row)
    {
        if (!HasRoundReferences(row)) return row;
        var rounds = graph.Messages.Where(m => m.RunId == row.RunId && m.ConversationId == row.ConversationId &&
            m.Id.StartsWith("tool_", StringComparison.Ordinal) && m.Role == StoredMessageRole.Model &&
            m.Status == StoredMessageStatus.Success).ToDictionary(m => m.Id, StringComparer.Ordinal);
        if (rounds.Count == 0) return row;
        var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
        var parts = payload["segments"]!.AsArray();
        bool changed = false;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i] is not JsonObject stub || stub["type"]?.ToString() != "tool" ||
                stub["toolRoundId"]?.ToString() is not { Length: > 0 } roundId ||
                stub["toolCallId"]?.ToString() is not { Length: > 0 } callId ||
                !rounds.TryGetValue(roundId, out var round) ||
                !round.Payload.Element.TryGetProperty("segments", out var body) || body.ValueKind != JsonValueKind.Array)
                continue;
            var hits = body.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("type", out var type) && type.ToString() == "tool" &&
                item.TryGetProperty("toolCallId", out var id) && id.ToString() == callId).Take(2).ToArray();
            if (hits.Length != 1) continue;
            var tool = JsonNode.Parse(hits[0].GetRawText())!.AsObject();
            tool.Remove("responseOutputItems");
            tool.Remove("responseOutputItemProvider");
            tool["toolRoundId"] = roundId;
            parts[i] = tool;
            changed = true;
        }
        return changed ? new StoredMessage(row.Id, row.ConversationId, row.ParentId, row.RunId, row.RunSequence,
            row.Role, row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass,
            new JsonObjectPayload(payload.ToJsonString())) : row;
    }

    private static bool HasRoundReferences(StoredMessage row) =>
        row.Role == StoredMessageRole.Model && !ProtocolRow(row) &&
        row.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object &&
            s.TryGetProperty("toolRoundId", out var id) && id.ValueKind == JsonValueKind.String);

    private static JsonObjectPayload RemapRoundReferences(StoredMessage row, IReadOnlyDictionary<string, string> ids)
    {
        if (!row.Payload.Element.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array ||
            !segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty("toolRoundId", out var id) && id.ValueKind == JsonValueKind.String))
            return row.Payload;
        var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
        foreach (var item in payload["segments"]!.AsArray().OfType<JsonObject>())
        {
            if (item["toolRoundId"]?.ToString() is not { } source) continue;
            if (ids.TryGetValue(source, out string? target)) item["toolRoundId"] = target;
            else item.Remove("toolRoundId");
        }
        return new JsonObjectPayload(payload.ToJsonString());
    }
}
