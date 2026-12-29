using System;
using Agora.Storage;

namespace AgoraDesktop;

// One editor, including repeated Run Now saves. Advance the expected store
// revision and the dirty baseline only after SaveTaskEdit succeeds.
internal sealed class TaskEditorDraft
{
    private sealed record Snapshot(string Name, string Prompt, TaskModelSelection Selection, string? PromptId,
        string LegacyPrompt, string Cron, DateOnly Date, TimeOnly Time, bool Enabled, bool OneShot);

    private ScheduledAgentTask? persisted;
    private Snapshot baseline;
    public string Id { get; }
    public string Prompt { get; set; }
    public TaskModelSelection Selection { get; set; }
    public string? PromptId { get; private set; }
    public string LegacyPrompt { get; private set; }
    public TaskScheduleDraft Schedule { get; }

    public TaskEditorDraft(ScheduledAgentTask? original)
    {
        persisted = original;
        Id = original?.Id ?? Guid.NewGuid().ToString("N");
        Prompt = original?.Prompt ?? "";
        Selection = original?.Selection ?? new("");
        PromptId = original?.SystemPromptId;
        LegacyPrompt = original?.SystemPrompt ?? "";
        Schedule = new TaskScheduleDraft(original);
        baseline = Capture(original?.Name);
    }

    public void SelectPrompt(string? id)
    {
        PromptId = id;
        LegacyPrompt = "";
    }

    private Snapshot Capture(string? name) => new(name?.Trim() ?? "", Prompt, Selection, PromptId,
        LegacyPrompt, Schedule.Cron, Schedule.Date, Schedule.Time, Schedule.Enabled,
        Schedule.Mode == TaskScheduleDraft.Repeat.Once);

    public bool HasChanges(string? name) => baseline != Capture(name);

    public ScheduledAgentTask Save(AutomationStore store, string? name)
    {
        var next = Capture(name);
        var task = new ScheduledAgentTask(Id, next.Name, next.Prompt, next.Cron, Schedule.RunAt, next.Selection.Model,
            next.LegacyPrompt, Schedule.Zone.Id, next.Enabled, NativePayload: persisted?.NativePayload,
            SystemPromptId: next.PromptId);
        persisted = store.SaveTaskEdit(persisted, task, DateTimeOffset.UtcNow, next.Selection);
        baseline = next;
        return persisted;
    }
}
