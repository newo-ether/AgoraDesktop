using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public static partial class OpenAiChatContext
{
    // Drop only an old prefix, never half a tool round. The newest legal user-anchored unit always survives.
    private static int TrimRequestMessages(JsonArray messages, OpenAiChatConfiguration configuration, JsonElement? tools)
    {
        if (configuration.RequestTokenBudget is not { } budget || configuration.OutputTextProjection is not null) return 0;
        int initial = configuration.InitialUserPrompt is null ? 0 : 1;
        var anchors = new List<int>();
        var pendingTools = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < messages.Count - initial; index++)
        {
            var row = messages[index]!.AsObject(); string? role = row["role"]?.GetValue<string>();
            if (role == "assistant" && row["tool_calls"] is JsonArray calls)
                foreach (var call in calls) pendingTools.Add(call!["id"]!.GetValue<string>());
            if (role == "tool" && row["tool_call_id"] is JsonValue id) pendingTools.Remove(id.GetValue<string>());
            // A synthetic user image row completes the preceding tool round, never split it off.
            if (role == "user" && pendingTools.Count == 0 && (index == 0 ||
                messages[index - 1]?["role"]?.GetValue<string>() != "tool" ||
                row["content"] is not JsonArray { Count: > 0 } parts ||
                parts[0]?["text"]?.GetValue<string>() != "[Tool result images]")) anchors.Add(index);
        }
        if (anchors.Count < 2) return 0;
        var fixedRows = messages.Where(node => node?["role"]?.GetValue<string>() is "system" or "developer").Select(node => node!.DeepClone()).ToArray();
        JsonArray Candidate(int start)
        {
            var result = new JsonArray(fixedRows.Select(node => node.DeepClone()).ToArray());
            foreach (var row in messages.Skip(start)) result.Add(row?.DeepClone());
            return result;
        }
        int Count(JsonArray rows)
        {
            var body = JsonNode.Parse(configuration.Options.Json)!.AsObject();
            body["model"] = configuration.ApiModel; body["stream"] = true; body["messages"] = rows.DeepClone();
            var projected = configuration.CompilePayload(JsonSerializer.SerializeToElement(body));
            // Wire-only continuation data is part of the conservative estimate as well.
            int estimate = ContextTokenEstimate.CountRequest(JsonSerializer.SerializeToElement(new { messages = rows }), tools);
            return Math.Max(estimate, ContextTokenEstimate.CountText(projected.GetRawText()) + (tools is { } definitions ? ContextTokenEstimate.CountText(definitions.GetRawText()) : 0));
        }
        int selected = 0;
        while (selected < anchors.Count - 1 && Count(Candidate(anchors[selected])) > budget) selected++;
        if (selected == 0) return 0;
        var retained = Candidate(anchors[selected]); messages.Clear();
        foreach (var row in retained) messages.Add(row?.DeepClone());
        return anchors[selected];
    }
}
