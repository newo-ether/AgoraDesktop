using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class AutomationStore
{
    public IReadOnlyList<JsonElement> ExportNativeTasks()
    {
        lock (gate) return Data.Tasks.Select(task =>
        {
            var row = task.NativePayload is null ? new JsonObject() : JsonNode.Parse(task.NativePayload)!.AsObject();
            row["id"] = task.Id; row["name"] = task.Name; row["prompt"] = task.Prompt; row["systemPrompt"] = task.SystemPrompt;
            if (task.SystemPromptId is not null) row["systemPromptId"] = task.SystemPromptId;
            else row.Remove("systemPromptId");
            row["modelId"] = task.Model.Length == 0 ? null : task.Model; row["cronExpr"] = task.Cron; row["runAt"] = task.RunAt?.ToUnixTimeMilliseconds();
            row["createdAt"] ??= 0L; row["agoraDesktopTimeZone"] = task.TimeZone;
            return JsonSerializer.SerializeToElement(row);
        }).ToArray();
    }

    public IReadOnlyList<JsonElement> ExportNativeLoops()
    {
        lock (gate) return Data.Loops.Select(loop => JsonSerializer.SerializeToElement(new
        {
            conversationId = loop.ConversationId, intervalMs = (long)loop.IntervalSeconds * 1000, prompt = loop.Prompt,
            cycleCount = loop.CycleCount, maxCycles = loop.MaxCycles
        })).ToArray();
    }

    public static IReadOnlyList<ScheduledAgentTask> DecodeNativeTasks(IEnumerable<JsonElement> rows)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return rows.Select(row =>
        {
            string id = NativeGraphCodec.Required(row, "id");
            if (!ids.Add(id)) throw new InvalidDataException("Duplicate archived task identity.");
            string zone = NativeGraphCodec.Text(row, "agoraDesktopTimeZone", TimeZoneInfo.Local.Id);
            TimeZoneInfo.FindSystemTimeZoneById(zone);
            string cron = NativeGraphCodec.Text(row, "cronExpr");
            if (cron.Length != 0) _ = Agora.Runtime.CronExpression.Parse(cron);
            DateTimeOffset? runAt = row.TryGetProperty("runAt", out var once) && once.ValueKind != JsonValueKind.Null ? DateTimeOffset.FromUnixTimeMilliseconds(once.GetInt64()) : null;
            if (runAt is not null && cron.Length != 0) throw new InvalidDataException("Task has both recurring and one-shot schedules.");
            return new ScheduledAgentTask(id, NativeGraphCodec.Required(row, "name"), NativeGraphCodec.Required(row, "prompt"), cron, runAt,
                NativeGraphCodec.Text(row, "modelId"), NativeGraphCodec.Text(row, "systemPrompt"), zone, NativePayload: row.GetRawText(),
                SystemPromptId: row.TryGetProperty("systemPromptId", out var promptId) ? promptId.GetString() : null);
        }).ToArray();
    }

    public static IReadOnlyList<ConversationLoop> DecodeNativeLoops(IEnumerable<JsonElement> rows)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return rows.Select(row =>
        {
            string id = NativeGraphCodec.Required(row, "conversationId");
            if (!ids.Add(id)) throw new InvalidDataException("Duplicate archived Loop identity.");
            long interval = NativeGraphCodec.Number(row, "intervalMs");
            int max = checked((int)NativeGraphCodec.Number(row, "maxCycles", 10)), count = checked((int)NativeGraphCodec.Number(row, "cycleCount"));
            if (interval % 1000 != 0 || interval is < 10000 or > 604800000 || max is < 1 or > 100 || count < 0)
                throw new InvalidDataException("Archived Loop bounds are invalid.");
            return new ConversationLoop(id, (int)(interval / 1000), max, NativeGraphCodec.Text(row, "prompt", "Continue."), false, null, count);
        }).ToArray();
    }

    public void ImportNativeDefinitions(IReadOnlyList<ScheduledAgentTask> tasks, IReadOnlyList<ConversationLoop> loops, bool replace)
    {
        lock (gate)
        {
            var next = ImportedDefinitions(tasks, loops, replace, out var retired);
            Commit(next);
            RetireTasksThrough(retired);
        }
    }

    internal void ImportNativeSnapshot(SqliteConversationStore destination, string stagingPath, bool replace,
        IReadOnlyList<ScheduledAgentTask> tasks, IReadOnlyList<ConversationLoop> loops, CancellationToken token)
    {
        if (!ReferenceEquals(storage, destination)) throw new InvalidOperationException("Archive automation must share the destination graph store.");
        lock (gate)
        {
            if (Data.Loops.Any(loop => loop.Active)) throw new InvalidOperationException("Stop active Loops before importing conversations.");
            var next = ImportedDefinitions(tasks, loops, replace, out var retired);
            destination.ImportNativeSnapshot(stagingPath, replace, token, JsonSerializer.Serialize(next));
            RetireTasksThrough(retired);
        }
    }

    private Document ImportedDefinitions(IReadOnlyList<ScheduledAgentTask> tasks, IReadOnlyList<ConversationLoop> loops,
        bool replace, out long retired)
    {
        var current = Data;
        var floor = retiredTaskRevision;
        if (replace)
            foreach (var previous in current.Tasks) floor = Math.Max(floor, previous.Revision);
        retired = floor;
        var importedTasks = tasks.Select(task => task with
        {
            Enabled = false, NextFireAt = null, Revision = Math.Max(task.Revision, checked(floor + 1))
        }).ToArray();
        var importedLoops = loops.Select(loop => loop with { Active = false, NextFireAt = null }).ToArray();
        return current with
        {
            Tasks = replace ? importedTasks : current.Tasks.Concat(importedTasks.Where(task => !current.Tasks.Any(existing => existing.Id == task.Id))).ToArray(),
            Loops = replace ? importedLoops : current.Loops.Concat(importedLoops.Where(loop => !current.Loops.Any(existing => existing.ConversationId == loop.ConversationId))).ToArray(),
            Failures = replace ? [] : current.Failures,
            History = replace ? [] : current.History
        };
    }
}
