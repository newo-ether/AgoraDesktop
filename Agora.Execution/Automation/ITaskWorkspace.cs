using Agora.Storage;

namespace Agora.Execution;

// Task editing needs the selected model's availability, never its credentials.
public interface ITaskWorkspace : IModelLabels
{
    AutomationStore Automation { get; }
    string? ActivePromptId { get; }
    IReadOnlyList<SystemPromptChoice> ReadSystemPrompts();
    IReadOnlyList<DesktopModelReference> ReadEnabledModels();
    bool CanRunTask(string model);
    Task<string?> RunTaskNowAsync(ScheduledAgentTask task);
    Task<IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>> ReadTaskPreviewsAsync(
        AutomationHistory[] history);
}
