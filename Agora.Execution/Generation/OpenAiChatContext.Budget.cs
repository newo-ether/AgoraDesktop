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
        // Compose's limitContext rounds each atomic unit once. The full context ring
        // instead rounds the sum once. Keep those two independent rounding boundaries.
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }), tools,
            configuration.ApiModel, initial != 0);
        long remaining = Math.Max(1L, (long)budget - estimate.System - estimate.Tools);
        int selected = -1;
        int index = messages.Count - initial - 1;
        while (index >= 0)
        {
            int last = index;
            // A synthetic user image projection follows the result rows but does
            // not make the preceding tool round a legal place to start history.
            if (index > 0 && Role(index) == "user" && Role(index - 1) == "tool" &&
                messages[index]?["content"] is JsonArray { Count: > 0 } parts &&
                parts[0]?["text"]?.GetValue<string>() == "[Tool result images]") index--;
            while (index > 0 && Role(index) == "tool") index--;
            if (Role(index) is "system" or "developer") break;
            long raw = 0;
            for (int i = index; i <= last; i++) raw += estimate.Rows[i];
            remaining -= ContextTokenEstimate.Margin(raw);
            if (selected >= 0 && remaining < 0) break;
            if (Role(index) == "user") selected = index;
            if (selected >= 0 && remaining <= 0) break;
            index--;
        }
        // No ordinary user at all means no replayable history. Keep only fixed
        // system instructions and an optional initial user prompt.
        if (selected < 0) selected = messages.Count - initial;
        if (selected == 0 || Role(selected - 1) is "system" or "developer") return 0;
        string? Role(int i) => messages[i]?["role"]?.GetValue<string>();
        var fixedRows = messages.Where(node => node?["role"]?.GetValue<string>() is "system" or "developer").ToArray();
        // Reparent the retained rows without cloning embedded image data.
        var kept = messages.Skip(selected).ToArray();
        messages.Clear();
        foreach (var row in fixedRows) messages.Add(row);
        foreach (var row in kept) messages.Add(row);
        return selected;
    }
}
