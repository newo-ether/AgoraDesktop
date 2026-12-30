using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private sealed record Part(int Slot, string Text, object? Activity = null, bool Error = false, string? ErrorCode = null,
        string? ImageReference = null);

    internal static object ToolActivity(JsonElement segment, long durationMs, StoredMessageStatus status)
    {
        var tool = ToolLabels.Resolve(segment);
        var state = tool.State switch
        {
            "FAILED" or "TIMED_OUT" => "failed",
            "STOPPED" => "stopped",
            "COMPLETED" or "EMPTY" or "BACKGROUND_RUNNING" => "succeeded",
            _ when status == StoredMessageStatus.Stopped => "stopped",
            _ when status == StoredMessageStatus.Error => "failed",
            _ when status == StoredMessageStatus.Success => "succeeded",
            _ => "running"
        };
        var detail = tool.RawResult ?? tool.RawStructuredResult ?? tool.RawTextResult;
        var progress = state == "running" && segment.TryGetProperty("toolProgressPercent", out var percent) &&
            percent.ValueKind == JsonValueKind.Number && percent.TryGetDouble(out double n) && double.IsFinite(n)
            ? Math.Clamp(n, 0, 100) / 100 : (double?)null;
        return new
        {
            type = "tool", toolName = tool.Name, state, durationMs, arguments = tool.RawArguments ?? "",
            // Keep display fields distinct from the model-facing text. Do not pass a provider trace,
            // native image path, or a complete persisted tool segment through the remote channel.
            displayName = Text(segment, "toolDisplayName"), target = Text(segment, "toolTarget"),
            displayState = tool.State switch
            {
                "CALLING" when state == "running" => "calling",
                "EMPTY" => "empty", "BACKGROUND_RUNNING" => "background_running",
                "TIMED_OUT" => "timed_out", _ => (string?)null
            },
            progressFraction = progress,
            resultText = tool.RawTextResult, structuredResult = tool.RawStructuredResult,
            result = state == "running" ? tool.LiveOutput ?? detail ?? "" : detail ?? tool.ErrorMessage ?? ""
        };
    }

    // Preserve interleaved answer and tool segments in native order. A visible
    // tool reference is expanded by ResolveDisplayMessage, never by exposing
    // the hidden provider request or its side-chain messages.
    internal IEnumerable<object> Project(StoredMessage row, Actions? actions, string? modelName)
    {
        var user = row.Role == StoredMessageRole.User;
        var files = user ? HistoryFiles(row) : null;
        var payload = row.Payload.Element;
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
                        parts.Add(new(slot, "", ToolActivity(segment, durationMs, row.Status),
                            ImageReference: ViewImage(row, segment, slot)?.Reference));
                        break;
                    case "thought" when content.Length > 0:
                        parts.Add(new(slot, content, new { type = "thought", durationMs }));
                        break;
                    case "answer" when content.Length > 0:
                        parts.Add(new(slot, content));
                        break;
                    case "error" when content.Length > 0:
                        parts.Add(new(slot, content, Error: true, ErrorCode: Text(segment, "errorCode")));
                        break;
                }
            }
        }
        // A compact marker has zero ordinary text on every gateway version.
        // Export only the same visible summary and error as the native detail sheet.
        var text = compact == null ? Text(payload, "text") ?? "" : "";
        var compactDetail = compact == null || user ? null : Text(payload, "text");
        if (!user && compact == "failed" &&
            (Text(payload, "statusDetail") ?? Text(payload, "error")) is { Length: > 0 } failure)
            compactDetail = string.IsNullOrWhiteSpace(compactDetail) ? failure : compactDetail + "\n\n" + failure;
        // A successful tool or a partial answer says nothing about how the reply ended.
        // The terminal marker belongs to the final display part, even if it has no text.
        var terminal = user || compact != null ? null :
            row.Status == StoredMessageStatus.Stopped ? "stopped" :
            row.Status == StoredMessageStatus.Error || row.Role == StoredMessageRole.Error ? "failed" : null;
        var retry = user || compact != null || row.Status is StoredMessageStatus.Stopped or
            StoredMessageStatus.Success or StoredMessageStatus.Error ? null : MessagePresentation.Retry(payload);
        if (parts.Count == 0 || text.Length > 0 && parts.All(part => part.Activity != null))
            parts.Add(new(0, text, Error: terminal == "failed" && !string.IsNullOrWhiteSpace(text)));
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
                askUserReply = user && MessageSource.Decode(Text(payload, "source")) is
                    { Kind: MessageSource.AskUserKind, AskUser.Count: > 0 },
                clientId = user ? Text(payload, "filoClientId") : null,
                part.Text, part.Activity, part.ErrorCode, compaction = compact, compactDetail,
                generationStatus = i == parts.Count - 1 ? terminal : null,
                retry = i == parts.Count - 1 ? retry : null,
                attachmentNames = files?.Names,
                imageLinks = part.ImageReference is { } image ? new[] { image } : files?.Images.Select(f => f.Reference),
                artifacts = files?.Downloads.Select(f => new { f.Name, f.Mime, f.Reference }),
                tokenUsage = i == parts.Count - 1 ? usage : null,
                actions = i == parts.Count - 1 ? actions : null
            };
        }
    }
}
