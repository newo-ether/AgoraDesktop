using System.Text.Json;
using Agora.Storage;
using static Agora.Execution.ChatPath;

namespace Agora.Execution;

// Both manual and automatic summaries retain physical tool rounds in transcript
// order. An empty suffix is valid. Null means nothing can be compacted automatically.
internal static class CompactHistory
{
    internal static string? RetainedText(DurableGraphSnapshot graph, IReadOnlyList<StoredMessage> selected,
        int retainCount, bool automatic)
    {
        int nearest = selected.Count - 1;
        while (nearest >= 0 && (!selected[nearest].Id.StartsWith("compact_", StringComparison.Ordinal) ||
            selected[nearest].Status != StoredMessageStatus.Success)) nearest--;
        // Compose keeps physical messages, including each tool result. Never split a tool
        // request from its results when the requested retention boundary falls inside a round.
        var active = ExpandToolResults(graph.Messages, selected.Skip(nearest + 1)
            .Where(m => !m.Id.StartsWith("compact_", StringComparison.Ordinal)))
            .Where(m => !IsNormalMessage(m) || !string.IsNullOrWhiteSpace(MessageText(m)) ||
                m.Payload.Element.TryGetProperty("images", out var images) && images is { ValueKind: JsonValueKind.Array } &&
                images.GetArrayLength() > 0).ToArray();
        int cut = Math.Max(0, active.Length - retainCount);
        while (cut > 0 && cut < active.Length && active[cut].Role == StoredMessageRole.User &&
               !IsNormalMessage(active[cut]) && active[cut - 1].RunId == active[cut].RunId &&
               !IsNormalMessage(active[cut - 1])) cut--;
        // Only automatic compaction requires a non-empty prefix. Manual compaction sends
        // the selected context even if all recent rows will be copied into the result.
        if (automatic && cut == 0) return null;
        return string.Join("\n\n", active.Skip(cut).Select(RetainedMessage));
    }

    internal static IEnumerable<StoredMessage> ExpandToolResults(IReadOnlyCollection<StoredMessage> allRows,
        IEnumerable<StoredMessage> rows)
    {
        ILookup<string?, StoredMessage>? legacyResults = null;
        var protocolChildren = allRows
            .Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal) || m.Id.StartsWith("result_", StringComparison.Ordinal))
            .ToLookup(m => m.ParentId);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<StoredMessage> WalkSideChain(StoredMessage node, string runId)
        {
            // Preserve depth-first wire order without recursing per tool round.
            var pending = new Stack<StoredMessage>();
            pending.Push(node);
            while (pending.TryPop(out var current))
            {
                if (current.RunId != runId || !emitted.Add(current.Id)) continue;
                yield return current;
                foreach (var child in protocolChildren[current.Id].Where(c => c.RunId == runId)
                    .OrderByDescending(c => c.RunSequence).ThenByDescending(c => c.Timestamp)
                    .ThenByDescending(c => c.Id, StringComparer.Ordinal))
                    pending.Push(child);
            }
        }
        foreach (var row in rows)
        {
            var toolRoots = protocolChildren[row.Id]
                .Where(c => c.RunId == row.RunId && c.Id.StartsWith("tool_", StringComparison.Ordinal))
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            if (toolRoots.Length > 0)
            {
                foreach (var root in toolRoots)
                    foreach (var item in WalkSideChain(root, row.RunId)) yield return item;
                bool inFlight = row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or
                    StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
                if (!inFlight && (!string.IsNullOrWhiteSpace(MessageText(row)) || HasUncommittedToolSegments(row)) &&
                    emitted.Add(row.Id))
                    yield return row;
                continue;
            }
            if (!emitted.Add(row.Id)) continue;
            yield return row;
            if (row.Role != StoredMessageRole.Model || IsNormalMessage(row)) continue;
            // Older graphs represent tool results as user rows. Build this
            // index only if encountered, preserving source order for sequence ties.
            legacyResults ??= allRows.Where(m => m.Role == StoredMessageRole.User &&
                m.Status == StoredMessageStatus.Success).ToLookup(m => m.ParentId);
            foreach (var result in legacyResults[row.Id].Where(m => m.RunId == row.RunId).OrderBy(m => m.RunSequence))
                if (emitted.Add(result.Id)) yield return result;
        }
    }

    private static bool HasUncommittedToolSegments(StoredMessage message) =>
        message.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(segment => segment.ValueKind == JsonValueKind.Object &&
            segment.TryGetProperty("type", out var type) && type.GetString() == "tool" &&
            !segment.TryGetProperty("toolRoundId", out _));

    internal static string RetainedMessage(StoredMessage message)
    {
        var payload = message.Payload.Element;
        bool request = message.Id.StartsWith("tool_", StringComparison.Ordinal);
        bool result = message.Id.StartsWith("result_", StringComparison.Ordinal);
        string text;
        if (request || result)
        {
            string label = request ? "Assistant tool request" : "Tool result";
            var tools = OpenAiChatContext.ToolSegments(payload).ToArray();
            text = tools.Length == 0 ? $"[{label}]\n" + MessageText(message) : string.Join("\n\n", tools.Select(tool =>
            {
                string name = Field(tool, "toolName");
                if (string.IsNullOrWhiteSpace(name)) name = "unknown";
                return $"[{label}: {name}]\n" + Field(tool, request ? "toolArgs" : "toolResult");
            }));
        }
        else text = (message.Role == StoredMessageRole.User ? "[User]\n" : "[Assistant]\n") + MessageText(message);
        if (payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
            text += $"\n[Attached images: {images.GetArrayLength()}]";
        return text;

        static string Field(JsonElement item, string key) => item.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
    }

    internal static string CompactText(string text, bool success, string retained)
    {
        string clean = NormalizeCompactOutput(text);
        if (!success || string.IsNullOrWhiteSpace(clean)) return clean;
        return retained.Length == 0 ? clean.Trim() : clean.Trim() + "\n\n--- Recent messages (verbatim) ---\n\n" + retained;
    }

    private static string NormalizeCompactOutput(string text)
    {
        const string start = "<context_summary>";
        const string end = "</context_summary>";
        string candidate = text.TrimStart();
        if (candidate.Length == 0) return text;
        if (start.StartsWith(candidate, StringComparison.Ordinal)) return "";
        if (!candidate.StartsWith(start, StringComparison.Ordinal)) return text;
        var body = candidate[start.Length..];
        if (body.StartsWith("\r\n", StringComparison.Ordinal)) body = body[2..];
        if (body.StartsWith('\n')) body = body[1..];
        int closing = body.LastIndexOf(end, StringComparison.Ordinal);
        if (closing >= 0 && body.AsSpan(closing + end.Length).IsWhiteSpace()) return body[..closing].TrimEnd();
        for (int length = Math.Min(end.Length - 1, body.Length); length > 0; length--)
        {
            if (!end.AsSpan().StartsWith(body.AsSpan(^length), StringComparison.Ordinal)) continue;
            body = body[..^length];
            if (body.EndsWith("\r\n", StringComparison.Ordinal)) body = body[..^2];
            if (body.EndsWith('\n')) body = body[..^1];
            break;
        }
        return body;
    }
}
