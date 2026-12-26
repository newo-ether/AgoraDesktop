using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Part(int Slot, string Text, object? Activity = null, bool Error = false);

    // Preserve interleaved answer and tool segments in native order. A visible
    // tool reference is expanded by ResolveDisplayMessage, never by exposing
    // the hidden provider request or its side-chain messages.
    private static IEnumerable<object> Project(StoredMessage row, JsonObjectPayload? patch,
        Actions? actions, string? modelName)
    {
        var user = row.Role == StoredMessageRole.User;
        var payload = (patch ?? row.Payload).Element;
        string? compact = row.Id.StartsWith("compact_", StringComparison.Ordinal) ? row.Status switch
        {
            StoredMessageStatus.Success => "completed",
            StoredMessageStatus.Stopped => "stopped",
            StoredMessageStatus.Error => "failed",
            _ => "running"
        } : null;
        var parts = new List<Part>();
        if (!user && compact == null && payload.TryGetProperty("segments", out var segments) &&
            segments.ValueKind == JsonValueKind.Array)
        {
            int slot = 0;
            foreach (var segment in segments.EnumerateArray())
            {
                slot++;
                if (segment.ValueKind != JsonValueKind.Object) continue;
                string content = Text(segment, "content") ?? "";
                long durationMs = segment.TryGetProperty("durationMs", out var duration) && duration.ValueKind == JsonValueKind.Number &&
                    duration.TryGetInt64(out var ms) ? Math.Max(ms, 0) : 0;
                switch (Text(segment, "type"))
                {
                    case "tool" or "hosted_tool":
                        string result = Text(segment, "toolResult") ?? "";
                        parts.Add(new(slot, "", new { type = "tool", toolName = Text(segment, "toolName") ?? "Tool",
                            arguments = Text(segment, "toolArgs") ?? "", result, durationMs,
                            state = Text(segment, "toolState") ?? (patch == null || result.Length > 0 ? "succeeded" : "running") }));
                        break;
                    case "thought" when content.Length > 0:
                        parts.Add(new(slot, content, new { type = "thought", durationMs }));
                        break;
                    case "answer" when content.Length > 0:
                        parts.Add(new(slot, content));
                        break;
                    case "error" when content.Length > 0:
                        parts.Add(new(slot, content, Error: true));
                        break;
                }
            }
        }
        var text = compact == null ? Text(payload, "text") ?? "" : "";
        if (parts.Count == 0 || text.Length > 0 && parts.All(part => part.Activity != null))
            parts.Add(new(0, text));
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            yield return new
            {
                id = i == 0 ? row.Id : $"segment:{row.Id}:{part.Slot}", groupId = row.Id,
                turnId = row.RunId, nativeId = row.Id, row.Timestamp, modelName,
                role = user ? "user" : "assistant", error = part.Error || row.Role == StoredMessageRole.Error,
                clientId = user ? Text(payload, "filoClientId") : null,
                part.Text, part.Activity, compaction = compact,
                actions = i == parts.Count - 1 ? actions : null
            };
        }
    }
}
