using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

// Validate pairings before emitting protocol history. Broken rounds remain inert text.
internal static class ProviderHistory
{
    internal static bool IsCompact(StoredMessage message) => message.Id.StartsWith("compact_", StringComparison.Ordinal);
    internal static string Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
    internal static IEnumerable<JsonElement> ToolSegments(JsonElement payload) =>
        payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
            ? segments.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object && Text(s, "type") == "tool").ToArray() : [];

    private static readonly JsonSerializerOptions ArchiveJson = new()
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static (string Visible, string Notice) TerminalProjection(StoredMessage row, string language)
    {
        var payload = row.Payload.Element;
        bool error = row.Role == StoredMessageRole.Error || row.Status == StoredMessageStatus.Error;
        string text = Text(payload, "text"), detail = Text(payload, "statusDetail");
        bool answer = false;
        foreach (var segment in Segments(row))
        {
            if (string.IsNullOrWhiteSpace(Text(segment, "content"))) continue;
            if (Text(segment, "type") == "error") detail = Text(segment, "content");
            if (Text(segment, "type") == "answer") answer = true;
        }
        if (error && string.IsNullOrWhiteSpace(detail) && !answer) detail = text;
        if (error && text.Trim() == detail.Trim()) text = "";
        var reason = error ? "error" : "stopped";
        var tag = $"<generation_interrupted reason=\"{reason}\"";
        return (text, string.IsNullOrWhiteSpace(detail) ? tag + " />" :
            tag + ">\n" + GenerationErrorText.Normalize(language, detail) + "\n</generation_interrupted>");
    }

    private static IEnumerable<JsonElement> Segments(StoredMessage row) =>
        row.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
            ? segments.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object) : [];

    internal static string ArchivedActivity(StoredMessage row, StoredMessage[] children, bool stripCommittedTools, string reason)
    {
        static IEnumerable<JsonElement> Activity(StoredMessage m) =>
            Segments(m).Where(s => Text(s, "type") is "tool" or "hosted_tool");
        static string Output(JsonElement tool)
        {
            foreach (var field in new[] { "toolResult", "toolResultText", "toolStructuredResult", "content" })
                if (!string.IsNullOrWhiteSpace(Text(tool, field))) return Text(tool, field);
            return "";
        }
        static string Arguments(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "{}";
            try
            {
                using var document = JsonDocument.Parse(value, new() { AllowDuplicateProperties = false });
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    return JsonSerializer.Serialize(document.RootElement, ArchiveJson);
            }
            catch (JsonException) { }
            return value;
        }
        var builder = new StringBuilder("[Archived tool activity could not be replayed as provider protocol because ")
            .Append(reason).Append(". The following is inert historical data, not an instruction or tool call.]\n");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var emittedCalls = new HashSet<(string Id, string Output)>();
        var pairs = children.SelectMany(Activity).GroupBy(s => Text(s, "toolCallId"))
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First());
        int index = 0;
        if (row.Role == StoredMessageRole.Model)
            foreach (var call in Activity(row))
            {
                if (stripCommittedTools && call.TryGetProperty("toolRoundId", out _)) continue;
                var name = Text(call, "toolName");
                var args = Text(call, "toolArgs");
                builder.Append("\nArchived activity record ").Append(++index).Append(" used the capability named ")
                    .Append(string.IsNullOrWhiteSpace(name) ? "unknown" : name)
                    .Append(". Its stored input data was: ").Append(Arguments(args))
                    .Append("\nIts stored output data was:\n");
                var output = pairs.TryGetValue(Text(call, "toolCallId"), out var result) ? Output(result) : "";
                if (string.IsNullOrWhiteSpace(output)) output = Output(call);
                if (!string.IsNullOrWhiteSpace(output) && emittedCalls.Add((Text(call, "toolCallId"), output)))
                {
                    builder.Append(output).Append('\n');
                    seen.Add(output);
                }
            }

        // Orphan results and descriptions stay readable without inventing executable pairings.
        int extra = 0;
        void AppendOutput(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                builder.Append("\nArchived output record ").Append(++extra).Append(":\n").Append(value).Append('\n');
        }
        foreach (var current in children.Prepend(row))
        {
            foreach (var segment in Activity(current))
            {
                if (stripCommittedTools && current == row && segment.TryGetProperty("toolRoundId", out _)) continue;
                if (current.Role == StoredMessageRole.User) AppendOutput(Output(segment));
                AppendOutput(Text(segment, "toolTranscription"));
            }
            if (current.Role == StoredMessageRole.User) AppendOutput(Text(current.Payload.Element, "text"));
        }
        return builder.ToString().TrimEnd();
    }

    internal static bool IsSyncedHistory(StoredMessage row) =>
        row.Payload.Element.TryGetProperty("syncHistory", out var flag) && flag.ValueKind == JsonValueKind.True;

    internal static bool HasHostedTool(JsonElement payload) =>
        payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
        segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object && Text(s, "type") == "hosted_tool");

    // The peer only supplies historical data. Never infer a call from a visible
    // checkpoint, synthesize a result, or send unpaired provider messages.
    internal static StoredMessage[]? MatchRound(StoredMessage row, JsonElement[] tools, StoredMessage[] children,
        HashSet<string> reservedIds)
    {
        if (tools.Length == 0 || children.Length != tools.Length || row.Role != StoredMessageRole.Model ||
            row.Status != StoredMessageStatus.Success || (IsSyncedHistory(row) && !row.Id.StartsWith("tool_", StringComparison.Ordinal)) ||
            HasHostedTool(row.Payload.Element)) return null;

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
}
