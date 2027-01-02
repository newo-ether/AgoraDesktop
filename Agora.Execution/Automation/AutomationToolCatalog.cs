using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class AutomationToolCatalog(AutomationStore automation, TimeProvider clock, Func<bool> enabled,
    Action registerProvider, Func<int, int, string?, TaskProviderMap, ConversationLoop> startLoop, Func<bool> stopLoop)
{
    internal IEnumerable<AgentTool> Definitions(string conversation, string defaultModel, ConversationLoop? claim)
    {
        if (string.IsNullOrWhiteSpace(conversation) || claim != null && claim.ConversationId != conversation) yield break;
        foreach (var tool in LoopControls(conversation, claim)) yield return tool;
        if (claim != null) yield break;
        var providers = automation.TaskProviders;
        AgentTool Tool(string name, string description, string schema, Func<JsonElement, Task<object>> execute) =>
            new(name, description, new JsonObjectPayload(schema), async (args, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!enabled()) return new("Automation tools are disabled.", true);
                return new(JsonSerializer.Serialize(await execute(args).ConfigureAwait(false)));
            });
        yield return Tool("task_create", "Schedule a recurring background task outside this chat using five-field cron. Only on explicit user request.",
            """{"type":"object","properties":{"name":{"type":"string"},"prompt":{"type":"string"},"cron":{"type":"string"},"model":{"type":"string"},"system_prompt":{"type":"string"}},"required":["name","prompt","cron"],"additionalProperties":false}""",
            args =>
            {
                var model = args.TryGetProperty("model", out var selected) && !string.IsNullOrWhiteSpace(selected.GetString()) ? selected.GetString()! : defaultModel;
                var task = new ScheduledAgentTask(Guid.NewGuid().ToString("N"), args.GetProperty("name").GetString()!,
                    args.GetProperty("prompt").GetString()!, args.GetProperty("cron").GetString()!, null, model,
                    args.TryGetProperty("system_prompt", out var prompt) ? prompt.GetString() ?? "" : "", TimeZoneInfo.Local.Id, true);
                var selection = providers.Select(model);
                if (automation.TaskProviders.Resolve(selection) == null)
                    throw new InvalidOperationException("The selected provider is no longer available.");
                registerProvider();
                var saved = automation.SaveTaskEdit(null, task, clock.GetUtcNow(), selection);
                return Task.FromResult<object>(saved);
            });
        yield return Tool("task_list", "List saved tasks with their IDs, schedules, enabled status, and next run times.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            _ => Task.FromResult<object>(automation.Tasks));
        yield return Tool("task_delete", "Delete a scheduled task and its run history by exact ID or unique name. Only on explicit user request.",
            """{"type":"object","properties":{"id_or_name":{"type":"string"}},"required":["id_or_name"],"additionalProperties":false}""",
            args =>
            {
                var key = args.GetProperty("id_or_name").GetString();
                var tasks = automation.Tasks;
                var match = tasks.SingleOrDefault(value => value.Id == key) ?? tasks.Single(value => value.Name == key);
                automation.DeleteTask(match.Id);
                return Task.FromResult<object>(new { deleted = match.Id });
            });
        yield return Tool("loop_start", "Run the prompt at intervals in this chat for monitoring or follow-up. Call loop_stop when done.",
            """{"type":"object","properties":{"interval_seconds":{"type":"integer","minimum":10,"maximum":604800},"max_cycles":{"type":"integer","minimum":1,"maximum":100},"prompt":{"type":"string"}},"required":["interval_seconds"],"additionalProperties":false}""",
            args =>
            {
                return Task.FromResult<object>(startLoop(args.GetProperty("interval_seconds").GetInt32(),
                    args.TryGetProperty("max_cycles", out var maximum) ? maximum.GetInt32() : 10,
                    args.TryGetProperty("prompt", out var prompt) ? prompt.GetString() : null, providers));
            });
    }

    private IEnumerable<AgentTool> LoopControls(string conversation, ConversationLoop? claim)
    {
        AgentTool Control(string name, string description, Func<object> execute) =>
            new(name, description, new JsonObjectPayload("""{"type":"object","properties":{},"additionalProperties":false}"""),
                (args, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!enabled()) return Task.FromResult(new AgentToolResult("Automation tools are disabled.", true));
                    if (args.EnumerateObject().Any()) return Task.FromResult(new AgentToolResult($"{name} takes no arguments.", true));
                    return Task.FromResult(new AgentToolResult(JsonSerializer.Serialize(execute())));
                });
        yield return Control("loop_status", "Check this chat's loop schedule, progress and prompt. Active means future cycles; running includes the final turn.",
            () => Status(conversation, claim));
        yield return Control("loop_stop", "Stop future cycles in this chat without interrupting the current turn. No confirmation needed.",
            () => new { stopped = conversation, status = stopLoop() ? "stopped" : "already_stopped" });
    }

    private object Status(string conversation, ConversationLoop? claim)
    {
        var (loop, running) = automation.ReadLoopStatus(conversation, claim);
        if (loop == null) return new { active = false, running = false };
        return new
        {
            active = loop.Active, running, interval_seconds = loop.IntervalSeconds,
            cycle_count = loop.CycleCount, max_cycles = loop.MaxCycles,
            next_fire_at = loop.Active ? loop.NextFireAt?.ToUnixTimeMilliseconds() : null,
            prompt = loop.Prompt
        };
    }
}
