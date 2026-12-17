using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private OpenAiChatConfiguration ConfigurePlan(OpenAiChatConfiguration config, string? id)
    {
        if (id != null && PlanAfterCompact && !DisabledGroups(ChatSettings(id)).Contains("todo"))
            config.Plan = new(TodoEnabled, GoalEnabled);
        return config;
    }
}

// Only immutable records on the selected branch can enter context. Project them
// again under the admitted tool permissions, keeping summaries free of UI text.
internal sealed record CompactPlanProjection(bool Todos, bool Goal)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public string? Capture(ConversationPlan plan)
    {
        var data = new JsonObject();
        if (Todos && plan.Todos.Length > 0) data["todos"] = JsonSerializer.SerializeToNode(plan.Todos, Options);
        if (Goal && plan.Goal != null) data["goal"] = JsonSerializer.SerializeToNode(plan.Goal, Options);
        return data.Count == 0 ? null : data.ToJsonString();
    }

    internal string? Render(JsonElement payload)
    {
        if (!payload.TryGetProperty("planSnapshotJson", out var record) || record.ValueKind != JsonValueKind.String) return null;
        try
        {
            using var json = JsonDocument.Parse(record.GetString()!);
            var value = json.RootElement;
            if (value.ValueKind != JsonValueKind.Object) return null;
            var data = new JsonObject();
            if (Todos && value.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
            {
                var items = todos.Deserialize<PlanTodo[]>(Options);
                if (items != null && items.All(t => !string.IsNullOrWhiteSpace(t?.Content) &&
                    t.Status is "pending" or "in_progress" or "completed"))
                    data["todos"] = JsonSerializer.SerializeToNode(items, Options);
            }
            if (Goal)
            {
                if (value.TryGetProperty("clearGoal", out var clear) && clear.ValueKind == JsonValueKind.True) data["goal"] = null;
                else if (value.TryGetProperty("goal", out var goal) && goal.ValueKind == JsonValueKind.Object &&
                    goal.Deserialize<PlanGoal>(Options) is { Status: "active" or "paused" or "complete" or "blocked" } saved &&
                    !string.IsNullOrWhiteSpace(saved.Objective))
                    data["goal"] = JsonSerializer.SerializeToNode(saved, Options);
            }
            return data.Count == 0 ? null : "\n<conversation_plan>\n" + data.ToJsonString() + "\n</conversation_plan>";
        }
        catch (JsonException) { return null; }
    }
}
