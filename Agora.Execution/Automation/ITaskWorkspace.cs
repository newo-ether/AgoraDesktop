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

public sealed partial class DesktopRuntime : ITaskWorkspace
{
    string? ITaskWorkspace.ActivePromptId => Settings.ReadActivePromptId();

    bool ITaskWorkspace.CanRunTask(string model) =>
        ReadChatModels(model).Configuration is { } config && (model.Length == 0 || config.Model == model);

    Task<IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>> ITaskWorkspace.ReadTaskPreviewsAsync(
        AutomationHistory[] history) => Task.Run(() => Store.ReadTaskPreviews(history.Select(entry => entry.ConversationId)));
}
