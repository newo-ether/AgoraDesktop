using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;
using static Agora.Execution.StoredToolPayload;

namespace Agora.Execution;

internal sealed class ConversationPlanTools(RuntimeHost host, IConversationHeaders store,
    Action<RunEffectIdentity, bool, string?> setPlan,
    Func<bool> todosEnabled, Func<bool> goalsEnabled, Func<string, bool> allowed)
{
    public static ConversationPlan ReadPlan(StoredConversation? chat)
    {
        if (chat == null) return new([], null);
        T? Parse<T>(string key)
        {
            try { return Field(chat, key) is { } json ? JsonSerializer.Deserialize<T>(json, ToolJson) : default; }
            catch (JsonException) { return default; }
        }
        return new((Parse<PlanTodo[]>("todoJson") ?? []).Where(item => !string.IsNullOrWhiteSpace(item?.Content)).ToArray(),
            Parse<PlanGoal>("goalJson"));
    }

    internal IEnumerable<AgentTool> Definitions(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) yield break;
        AgentTool Tool(string name, string description, string schema) =>
            new(name, description, new(schema), (args, owner, ct) => ExecutePlanAsync(id, name, args, owner, ct));
        const string empty = """{"type":"object","properties":{}}""";
        if (todosEnabled())
        {
            yield return Tool("todo_read", "Read this conversation's todo list, shared across branches.", empty);
            yield return Tool("todo_update", "Replace the complete list in display order. An empty list clears it. Does not schedule work.",
                """{"type":"object","properties":{"todos":{"type":"array","items":{"type":"object","properties":{"content":{"type":"string"},"status":{"type":"string","enum":["pending","in_progress","completed"]}},"required":["content","status"]}}},"required":["todos"]}""");
        }
        if (goalsEnabled())
        {
            yield return Tool("goal_read", "Read this conversation's single objective, or null.", empty);
            yield return Tool("goal_update", "Replace the objective and status. To clear, use status clear and an empty objective.",
                """{"type":"object","properties":{"objective":{"type":"string"},"status":{"type":"string","enum":["active","paused","blocked","complete","clear"]}},"required":["objective","status"]}""");
        }
    }

    private Task<AgentToolResult> ExecutePlanAsync(string id, string name, JsonElement args, RunEffectIdentity? owner, CancellationToken ct)
    {
        var session = host.OpenConversation(id);
        return session.InvokeAsync(() =>
        {
            var goal = name.StartsWith("goal_", StringComparison.Ordinal);
            if (!(goal ? goalsEnabled() : todosEnabled()) || !allowed(id))
                return new AgentToolResult("Plan access is disabled.", true);
            if (name.EndsWith("_read", StringComparison.Ordinal))
            {
                var plan = ReadPlan(store.ReadChatHeader(id));
                return new AgentToolResult(goal ? JsonSerializer.Serialize(plan.Goal, ToolJson) : JsonSerializer.Serialize(plan.Todos, ToolJson));
            }
            if (owner == null || !session.OwnsToolBatch(owner)) return new AgentToolResult("No active tool pass.", true);
            string? value;
            if (goal)
            {
                var next = args.Deserialize<PlanGoal>(ToolJson)!;
                if (next.Status == "clear" && next.Objective == "") value = null;
                else if (string.IsNullOrWhiteSpace(next.Objective) || next.Status is not ("active" or "paused" or "blocked" or "complete"))
                    return new AgentToolResult("Provide an objective and valid status, or clear with an empty objective.", true);
                else value = JsonSerializer.Serialize(next, ToolJson);
            }
            else
            {
                var items = args.GetProperty("todos").Deserialize<PlanTodo[]>(ToolJson);
                if (items == null || items.Any(item => string.IsNullOrWhiteSpace(item?.Content) || item.Status is not ("pending" or "in_progress" or "completed")))
                    return new AgentToolResult("Each todo needs content and a valid status.", true);
                value = items.Length == 0 ? null : JsonSerializer.Serialize(items, ToolJson);
            }
            ct.ThrowIfCancellationRequested();
            setPlan(owner, goal, value);
            return new AgentToolResult(value ?? (goal ? "null" : "[]"));
        }, ct);
    }
}
