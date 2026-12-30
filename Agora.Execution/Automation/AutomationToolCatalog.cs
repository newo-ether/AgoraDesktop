using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class AutomationToolCatalog(AutomationStore automation, TimeProvider clock, Func<bool> enabled,
    Action registerProvider, Func<int, int, string?, TaskProviderMap, ConversationLoop> startLoop, Action stopLoop)
{
    internal IEnumerable<AgentTool> Definitions(string conversation, string defaultModel)
    {
        var providers = automation.TaskProviders;
        AgentTool Tool(string name, string description, string schema, Func<JsonElement, Task<object>> execute) =>
            new(name, description, new JsonObjectPayload(schema), async (args, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!enabled()) return new("Automation tools are disabled.", true);
                return new(JsonSerializer.Serialize(await execute(args).ConfigureAwait(false)));
            });
        yield return Tool("task_create", "Create an enabled recurring task with a five-field cron schedule.",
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
        yield return Tool("task_list", "List task definitions, enabled state and next occurrence.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            _ => Task.FromResult<object>(automation.Tasks));
        yield return Tool("task_delete", "Delete a task and all its execution history by exact ID or unique name.",
            """{"type":"object","properties":{"id_or_name":{"type":"string"}},"required":["id_or_name"],"additionalProperties":false}""",
            args =>
            {
                var key = args.GetProperty("id_or_name").GetString();
                var tasks = automation.Tasks;
                var match = tasks.SingleOrDefault(value => value.Id == key) ?? tasks.Single(value => value.Name == key);
                automation.DeleteTask(match.Id);
                return Task.FromResult<object>(new { deleted = match.Id });
            });
        yield return Tool("loop_start", "Start a timer for this conversation. Does not change the agent's tool loop.",
            """{"type":"object","properties":{"interval_seconds":{"type":"integer","minimum":10,"maximum":604800},"max_cycles":{"type":"integer","minimum":1,"maximum":100},"prompt":{"type":"string"}},"required":["interval_seconds"],"additionalProperties":false}""",
            args =>
            {
                return Task.FromResult<object>(startLoop(args.GetProperty("interval_seconds").GetInt32(),
                    args.TryGetProperty("max_cycles", out var maximum) ? maximum.GetInt32() : 10,
                    args.TryGetProperty("prompt", out var prompt) ? prompt.GetString() : null, providers));
            });
        yield return Tool("loop_stop", "Stop future timer cycles without cancelling a generation already in flight.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            _ => { stopLoop(); return Task.FromResult<object>(new { stopped = conversation }); });
    }
}
