using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Part(int Slot, string Text, object? Activity = null, bool Error = false);

    internal static object ToolActivity(JsonElement segment, long durationMs, StoredMessageStatus status)
    {
        var tool = ToolLabels.Resolve(segment);
        var state = tool.State switch
        {
            "FAILED" or "TIMED_OUT" => "failed",
            "STOPPED" => "stopped",
            "COMPLETED" or "EMPTY" => "succeeded",
            _ when status == StoredMessageStatus.Stopped => "stopped",
            _ when status == StoredMessageStatus.Error => "failed",
            _ when status == StoredMessageStatus.Success => "succeeded",
            _ => "running"
        };
        var detail = tool.RawResult ?? tool.RawStructuredResult ?? tool.RawTextResult;
        return new
        {
            type = "tool", toolName = tool.Name, state, durationMs, arguments = tool.RawArguments ?? "",
            result = state == "running" ? tool.LiveOutput ?? detail ?? "" : detail ?? tool.ErrorMessage ?? ""
        };
    }

    // Preserve interleaved answer and tool segments in native order. A visible
    // tool reference is expanded by ResolveDisplayMessage, never by exposing
    // the hidden provider request or its side-chain messages.
    private IEnumerable<object> Project(StoredMessage row, JsonObjectPayload? patch,
        Actions? actions, string? modelName)
    {
        var user = row.Role == StoredMessageRole.User;
        var files = user ? HistoryFiles(row) : null;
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
                        parts.Add(new(slot, "", ToolActivity(segment, durationMs, row.Status)));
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
        // Like branch actions, statistics belong to one native message even when the
        // presentation contains several thought, tool and answer parts.
        var usage = row.Role == StoredMessageRole.Model && compact == null
            ? ProviderTokenUsage.FromPersisted(payload) : null;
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
                attachmentNames = files?.Names, imageLinks = files?.Images.Select(f => f.Reference),
                artifacts = files?.Downloads.Select(f => new { f.Name, f.Mime, f.Reference }),
                tokenUsage = i == parts.Count - 1 ? usage : null,
                actions = i == parts.Count - 1 ? actions : null
            };
        }
    }
}
