using System.Text.Json;
using System.Text.Json.Serialization;
using Agora.Runtime;

namespace Agora.Storage;

public sealed record ScheduledAgentTask(string Id, string Name, string Prompt, string Cron, DateTimeOffset? RunAt,
    string Model, string SystemPrompt, string TimeZone, bool Enabled = false, DateTimeOffset? NextFireAt = null, long Revision = 0, string? NativePayload = null,
    string? SystemPromptId = null)
{
    [JsonIgnore] internal string? ProviderIdentity { get; init; }
    [JsonIgnore] public TaskModelSelection Selection => new(Model, ProviderIdentity);
}
public sealed record ConversationLoop(string ConversationId, int IntervalSeconds, int MaxCycles, string Prompt,
    bool Active, DateTimeOffset? NextFireAt, int CycleCount = 0, long Revision = 0);
public sealed record AutomationHistory(string Id, string Kind, string SourceId, string ConversationId, DateTimeOffset StartedAt,
    string Status, string? RunId = null, string? Detail = null, bool RemoveOnFinish = false);

public sealed record AutomationFailure(string Key, string Code, DateTimeOffset At);

// Definitions and occurrence claims share one document; the runtime persists it with the graph.
public sealed partial class AutomationStore
{
    private sealed record Document(int Version, ScheduledAgentTask[] Tasks, ConversationLoop[] Loops, AutomationHistory[] History,
        AutomationFailure[]? Failures = null)
    {
        // Only the local automation document carries bindings. Tool results and
        // portable task rows keep their original modelId format.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? TaskProviders
        {
            get => Tasks.Any(t => t.ProviderIdentity != null)
                ? Tasks.Where(t => t.ProviderIdentity != null).ToDictionary(t => t.Id, t => t.ProviderIdentity!)
                : null;
            init
            {
                if (value == null) return;
                for (int i = 0; i < Tasks.Length; ++i)
                    if (value.TryGetValue(Tasks[i].Id, out var provider))
                        Tasks[i] = Tasks[i] with { ProviderIdentity = provider };
            }
        }
    }
    private readonly object gate = new();
    private readonly string path;
    private readonly SqliteConversationStore? storage;
    private readonly Func<TaskProviderMap>? providerMap;
    public TaskProviderMap TaskProviders => providerMap?.Invoke() ?? new(new());
    private Document document;
    // A live editor or queued menu can outlast deletion or archive replacement.
    // One counter suffices for this store's lifetime. Nothing is exported.
    private long retiredTaskRevision = -1;

    // Called with gate held after deletion or archive replacement commits.
    private void RetireTasksThrough(long revision) =>
        retiredTaskRevision = Math.Max(retiredTaskRevision, revision);

    private Document Data => storage is null ? document : DecodeDocument(storage.ReadAutomationState()
        ?? throw new InvalidDataException("Automation state is missing."));

    public AutomationStore(string root, SqliteConversationStore? storage = null, Func<TaskProviderMap>? providerMap = null)
    {
        this.providerMap = providerMap;
        path = Path.Combine(root, "automation.json");
        this.storage = storage;
        string? saved = storage?.ReadAutomationState();
        document = saved is not null ? DecodeDocument(saved) : File.Exists(path) ? DecodeDocument(File.ReadAllText(path)) : new(1, [], [], []);
        if (storage is not null && saved is null)
            document = DecodeDocument(storage.InitializeAutomationState(JsonSerializer.Serialize(document)));
    }

    private static Document DecodeDocument(string json)
    {
        var value = JsonSerializer.Deserialize<Document>(json) ?? throw new InvalidDataException("Invalid automation store.");
        if (value.Version != 1 || value.Tasks is null || value.Loops is null || value.History is null ||
            value.Tasks.Select(task => task.Id).Distinct(StringComparer.Ordinal).Count() != value.Tasks.Length ||
            value.Loops.Select(loop => loop.ConversationId).Distinct(StringComparer.Ordinal).Count() != value.Loops.Length)
            throw new InvalidDataException("Unsupported or duplicated automation data.");
        return value;
    }
    public IReadOnlyList<AutomationFailure> Failures { get { lock (gate) return Data.Failures?.ToArray() ?? []; } }

    public (ScheduledAgentTask[] Tasks, AutomationHistory[] History, AutomationFailure[] Failures) ReadTaskOverview()
    {
        lock (gate)
        {
            var data = Data;
            return ([.. data.Tasks], [.. data.History], [.. data.Failures ?? []]);
        }
    }

    // One latest diagnostic per source. No exception messages, prompts or endpoints
    // are stored, and a failing once-per-second tick must not rewrite the document.
    public bool RecordFailure(AutomationFailure failure)
    {
        lock (gate)
        {
            var data = Data;
            if (failure.Key != "scheduler" &&
                !data.Tasks.Any(t => failure.Key == "task:" + t.Id) &&
                !data.Loops.Any(l => failure.Key == "loop:" + l.ConversationId)) return false;
            var failures = data.Failures ?? [];
            var previous = failures.FirstOrDefault(f => f.Key == failure.Key);
            if (previous != null && (previous.At > failure.At ||
                previous.Code == failure.Code && failure.At - previous.At < TimeSpan.FromMinutes(1))) return false;
            Commit(data with { Failures = failures.Where(f => f.Key != failure.Key).Append(failure).ToArray() });
            return true;
        }
    }

    public IReadOnlyList<ScheduledAgentTask> Tasks { get { lock (gate) return Data.Tasks.ToArray(); } }
    public (ConversationLoop? Loop, bool Running) ReadLoopStatus(string conversationId)
    {
        var status = ReadLoopOverview(conversationId);
        return (status.Loop, status.Running);
    }

    public (ConversationLoop? Loop, bool Running, AutomationFailure? Failure) ReadLoopOverview(string conversationId)
    {
        lock (gate)
        {
            var data = Data;
            var loop = data.Loops.FirstOrDefault(item => item.ConversationId == conversationId && item.Active);
            return (loop, loop is not null && data.History.LastOrDefault(item =>
                item.Kind == "loop" && item.ConversationId == conversationId)?.Status == "claimed",
                data.Failures?.FirstOrDefault(f => f.Key == "loop:" + conversationId));
        }
    }

    public IReadOnlyList<ConversationLoop> Loops { get { lock (gate) return Data.Loops.ToArray(); } }
    public IReadOnlyList<AutomationHistory> History { get { lock (gate) return Data.History.ToArray(); } }
    public void SaveTask(ScheduledAgentTask value, DateTimeOffset now) => SaveTaskCore(value, now, null, false);

    // Compare inside the same lock as the write. A task can be changed or deleted while its editor is open.
    public ScheduledAgentTask SaveTaskEdit(ScheduledAgentTask? expected, ScheduledAgentTask value, DateTimeOffset now,
        TaskModelSelection? selection = null) => SaveTaskCore(value, now, expected, true, selection);

    private ScheduledAgentTask SaveTaskCore(ScheduledAgentTask value, DateTimeOffset now, ScheduledAgentTask? expected, bool editing,
        TaskModelSelection? selection = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Id); ArgumentException.ThrowIfNullOrWhiteSpace(value.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Prompt);
        // An empty model follows the app default at execution time.
        ArgumentNullException.ThrowIfNull(value.Model);
        if (value.Model.Length != 0) ArgumentException.ThrowIfNullOrWhiteSpace(value.Model);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(value.TimeZone);
        if (value.Enabled && value.RunAt is null && string.IsNullOrWhiteSpace(value.Cron)) throw new ArgumentException("An enabled task requires a schedule.");
        if (value.RunAt is not null && !string.IsNullOrWhiteSpace(value.Cron)) throw new ArgumentException("A one-shot cannot also have a recurring schedule.");
        var next = value.RunAt ?? (string.IsNullOrWhiteSpace(value.Cron) ? null : CronExpression.Parse(value.Cron).Next(now, zone));
        if (value.Enabled && (next is null || next <= now)) throw new ArgumentException("Enabled task must have a future occurrence.");
        if (selection is { } chosen && chosen.Model != value.Model) throw new ArgumentException("The selected model has changed.");
        // Read the settings snapshot before taking the automation write lock.
        var candidate = selection ?? TaskProviders.Select(value.Model);
        lock (gate)
        {
            var data = Data;
            var previous = data.Tasks.SingleOrDefault(item => item.Id == value.Id);
            if (editing && previous != expected)
                throw new InvalidOperationException("This task has changed or was deleted. Reopen Tasks before saving.");
            var saved = value with
            {
                Revision = checked((previous?.Revision ?? retiredTaskRevision) + 1),
                NextFireAt = value.Enabled ? next : null,
                ProviderIdentity = selection == null && previous?.Model == value.Model
                    ? previous.ProviderIdentity : candidate.ProviderIdentity
            };
            Commit(data with { Tasks = previous is null ? [.. data.Tasks, saved] :
                data.Tasks.Select(item => item.Id == value.Id ? saved : item).ToArray() });
            return saved;
        }
    }

    public void RemoveTaskHistoryForConversation(string conversationId)
    {
        lock (gate)
        {
            var data = Data;
            if (!data.History.Any(item => item.ConversationId == conversationId)
                && !data.Loops.Any(loop => loop.ConversationId == conversationId)) return;
            // Preserve the running claim until settlement so DeleteTask still sees the
            // task as busy. Finish and startup reconciliation discard its tombstone.
            Commit(data with
            {
                History = data.History.Where(item => item.ConversationId != conversationId || item.Status == "claimed")
                    .Select(item => item.ConversationId == conversationId ? item with { RemoveOnFinish = true } : item).ToArray(),
                Loops = data.Loops.Where(l => l.ConversationId != conversationId).ToArray(),
                Failures = data.Failures?.Where(f => f.Key != "loop:" + conversationId).ToArray()
            });
        }
    }

    public void DeleteTask(string id) => DeleteTask(id, null);

    public void DeleteTask(ScheduledAgentTask expected) => DeleteTask(expected.Id, expected);

    private void DeleteTask(string id, ScheduledAgentTask? expected)
    {
        lock (gate)
        {
            var data = Data;
            var task = data.Tasks.SingleOrDefault(value => value.Id == id);
            if (expected != null && task != expected)
                throw new InvalidOperationException("This task has changed or was deleted. Reopen Tasks before deleting.");
            if (data.History.Any(item => item.Kind == "task" && item.SourceId == id && item.Status == "claimed"))
                throw new InvalidOperationException("This task is running.");
            var ids = data.History.Where(item => item.Kind == "task" && item.SourceId == id)
                .Select(item => item.ConversationId).ToHashSet(StringComparer.Ordinal);
            if (data.History.Any(item => ids.Contains(item.ConversationId) &&
                (item.Status == "claimed" || item.Kind == "task" && item.SourceId != id)))
                throw new InvalidOperationException("Task history is busy or shared.");
            var next = data with
            {
                Tasks = data.Tasks.Where(value => value.Id != id).ToArray(),
                Loops = data.Loops.Where(loop => !ids.Contains(loop.ConversationId)).ToArray(),
                Failures = data.Failures?.Where(f => f.Key != "task:" + id &&
                    !(f.Key.StartsWith("loop:", StringComparison.Ordinal) && ids.Contains(f.Key[5..]))).ToArray(),
                History = data.History.Where(item => !ids.Contains(item.ConversationId)).ToArray()
            };
            if (storage == null || ids.Count == 0) Commit(next);
            else storage.DeleteTaskHistory(id, ids, JsonSerializer.Serialize(next));
            if (task != null) RetireTasksThrough(task.Revision);
        }
    }
    public ConversationLoop StartLoop(string conversation, int seconds, int maximum, string? prompt, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversation);
        if (seconds is < 10 or > 604800 || maximum is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(seconds));
        lock (gate)
        {
            var data = Data;
            var previous = data.Loops.SingleOrDefault(value => value.ConversationId == conversation);
            if (previous?.Active == true) throw new InvalidOperationException("A Loop is already active.");
            var saved = new ConversationLoop(conversation, seconds, maximum, string.IsNullOrWhiteSpace(prompt) ? "Continue." : prompt.Trim(), true,
                now.AddSeconds(seconds), Revision: checked((previous?.Revision ?? -1) + 1));
            Commit(data with { Loops = data.Loops.Where(value => value.ConversationId != conversation).Append(saved).ToArray() });
            return saved;
        }
    }
    public void StopLoop(string conversation)
    {
        lock (gate)
        {
            var data = Data;
            Commit(data with { Loops = data.Loops.Select(value => value.ConversationId == conversation ? value with
                { Active = false, NextFireAt = null, Revision = checked(value.Revision + 1) } : value).ToArray() });
        }
    }
    public bool ClaimTask(ScheduledAgentTask expected, string conversation, DateTimeOffset now, bool manual = false)
    {
        lock (gate)
        {
            var data = Data;
            if (!data.Tasks.Contains(expected) || (!manual && (!expected.Enabled || expected.NextFireAt > now || expected.NextFireAt is null))) return false;
            var next = manual ? expected.NextFireAt : expected.RunAt is null ? CronExpression.Parse(expected.Cron).Next(now, TimeZoneInfo.FindSystemTimeZoneById(expected.TimeZone)) : null;
            var claimed = manual ? expected : expected with { NextFireAt = next, Enabled = next is not null, Revision = checked(expected.Revision + 1) };
            Commit(data with { Tasks = data.Tasks.Select(value => value == expected ? claimed : value).ToArray(),
                History = data.History.Append(new AutomationHistory(Guid.NewGuid().ToString("N"), "task", expected.Id, conversation, now, "claimed")).ToArray() });
            return true;
        }
    }
    public ConversationLoop? ClaimLoop(ConversationLoop expected, DateTimeOffset now)
    {
        lock (gate)
        {
            var data = Data;
            if (!data.Loops.Contains(expected) || !expected.Active || expected.NextFireAt > now || expected.NextFireAt is null) return null;
            var count = checked(expected.CycleCount + 1);
            var claimed = expected with { CycleCount = count, Active = count < expected.MaxCycles,
                NextFireAt = count < expected.MaxCycles ? now.AddSeconds(expected.IntervalSeconds) : null };
            Commit(data with { Loops = data.Loops.Select(value => value == expected ? claimed : value).ToArray(),
                History = data.History.Append(new AutomationHistory(Guid.NewGuid().ToString("N"), "loop", expected.ConversationId, expected.ConversationId, now, "claimed")).ToArray() });
            return claimed;
        }
    }
    public void Finish(string kind, string source, string conversation, string status, string? runId, string? detail, DateTimeOffset now,
        ConversationLoop? claimed = null)
    {
        lock (gate)
        {
            var data = Data;
            var history = data.History.LastOrDefault(value => value.Kind == kind && value.SourceId == source && value.ConversationId == conversation && value.Status == "claimed");
            if (history is null) return;
            if (history.RemoveOnFinish)
            {
                Commit(data with { History = data.History.Where(value => value.Id != history.Id).ToArray() });
                return;
            }
            Commit(data with { History = data.History.Select(value => value.Id == history.Id ? value with { Status = status, RunId = runId, Detail = detail } : value).ToArray(),
                Loops = claimed is null ? data.Loops : data.Loops.Select(value => value == claimed && value.Active ? value with
                    { NextFireAt = now.AddSeconds(value.IntervalSeconds) } : value).ToArray() });
        }
    }
    public void ReconcileStartup(DateTimeOffset now)
    {
        lock (gate)
        {
            var data = Data;
            Commit(data with
            {
                Loops = data.Loops.Select(value => value with { Active = false, NextFireAt = null, Revision = checked(value.Revision + 1) }).ToArray(),
                Tasks = data.Tasks.Select(value => !value.Enabled ? value : value.RunAt is { } once ? value with { Enabled = once > now, NextFireAt = once > now ? once : null } :
                    value with { NextFireAt = CronExpression.Parse(value.Cron).Next(now, TimeZoneInfo.FindSystemTimeZoneById(value.TimeZone)) }).ToArray(),
                History = data.History.Where(value => !value.RemoveOnFinish).Select(value => value.Status == "claimed" ? value with { Status = "interrupted", Detail = "Process ended; occurrence was not replayed." } : value).ToArray()
            });
        }
    }
    private void Commit(Document next)
    {
        if (storage is not null)
        {
            storage.WriteAutomationState(JsonSerializer.Serialize(next));
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, next); stream.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite: true); document = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
