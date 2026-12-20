using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public static partial class OpenAiChatContext
{
    private static bool IsSyncedHistory(StoredMessage row) =>
        row.Payload.Element.TryGetProperty("syncHistory", out var flag) && flag.ValueKind == JsonValueKind.True;

    private static bool HasHostedTool(JsonElement payload) =>
        payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object && Text(s, "type") == "hosted_tool");

    // The peer only supplies historical data. Never infer a call from a visible
    // checkpoint, synthesize a result, or send unpaired provider messages.
    private static StoredMessage[]? MatchSyncedRound(StoredMessage row, JsonElement[] tools, StoredMessage[] children,
        OpenAiChatConfiguration configuration, HashSet<string> reservedIds)
    {
        if (tools.Length == 0 || children.Length != tools.Length || row.Role != StoredMessageRole.Model ||
            row.Status != StoredMessageStatus.Success || !row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
            HasHostedTool(row.Payload.Element) || !CompatibleSignedRound(row, configuration)) return null;

        var results = new Dictionary<string, (StoredMessage Row, JsonElement Segment)>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (child.Role != StoredMessageRole.User || child.Status != StoredMessageStatus.Success ||
                HasHostedTool(child.Payload.Element)) return null;
            var segments = ToolSegments(child.Payload.Element).ToArray();
            if (segments.Length != 1) return null;
            var result = segments[0];
            if (!result.TryGetProperty("toolResult", out var output) || output.ValueKind != JsonValueKind.String ||
                !results.TryAdd(Text(result, "toolCallId"), (child, result))) return null;
        }

        var ordered = new StoredMessage[tools.Length];
        for (var i = 0; i < tools.Length; i++)
        {
            var tool = tools[i];
            var id = Text(tool, "toolCallId");
            var name = Text(tool, "toolName");
            if (!ValidIdentifier(id, 128) || !ValidIdentifier(name, 64) || reservedIds.Contains(id) ||
                !results.Remove(id, out var match) ||
                Text(match.Segment, "toolName") is { Length: > 0 } resultName && name != resultName ||
                !BelongsToRound(tool) || !BelongsToRound(match.Segment)) return null;
            try
            {
                using var args = JsonDocument.Parse(Text(tool, "toolArgs"), new() { AllowDuplicateProperties = false });
                if (args.RootElement.ValueKind != JsonValueKind.Object) return null;
            }
            catch (JsonException) { return null; }
            ordered[i] = match.Row;
        }
        foreach (var tool in tools) reservedIds.Add(Text(tool, "toolCallId"));
        return ordered;

        // Match OpenAiChatRequest's validation before any part of the batch is emitted.
        static bool ValidIdentifier(string value, int limit) => value.Length > 0 && value.Length <= limit &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        bool BelongsToRound(JsonElement segment) => Text(segment, "toolState") is "" or "succeeded" or "empty" or "failed" &&
            (Text(segment, "toolRoundId") is not { Length: > 0 } round || round == row.Id);
    }

    private static string SyncedArchive(StoredMessage row, StoredMessage[] children, bool stripCommittedTools)
    {
        // Android persists the same output as message text, a call segment, a
        // result segment and display fields. Keep a single readable copy, even
        // when a signed provider cannot accept the original round.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var namedCalls = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>();
        void Include(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value)) lines.Add(value);
        }
        void IncludeRow(StoredMessage current)
        {
            var payload = current.Payload.Element;
            Include(Text(payload, "text"));
            if (!payload.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) return;
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object || Text(segment, "type") is not ("tool" or "hosted_tool") ||
                    stripCommittedTools && current == row && segment.TryGetProperty("toolRoundId", out _)) continue;
                var id = Text(segment, "toolCallId");
                if (id.Length == 0 || namedCalls.Add(id))
                {
                    var call = $"{Text(segment, "toolName")} {id} {Text(segment, "toolState")} {Text(segment, "toolArgs")}";
                    Include(call.Trim());
                }
                foreach (var key in new[] { "toolResult", "toolResultText", "toolStructuredResult", "content" })
                {
                    var output = Text(segment, key);
                    if (string.IsNullOrWhiteSpace(output)) continue;
                    Include(output);
                    break;
                }
                Include(Text(segment, "toolTranscription"));
            }
        }
        IncludeRow(row);
        foreach (var child in children) IncludeRow(child);
        string label = row.Role == StoredMessageRole.Error ? "error" :
            row.Id.StartsWith("result_", StringComparison.Ordinal) ? "tool result" : "tool history";
        return "[Archived " + label + "]\n" + TerminalText(row, string.Join("\n", lines));
    }
}
