using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime : ITaskWorkspace
{
    public bool AutomationToolsEnabled => ReadSwitch("automationToolsEnabled", false);

    string? ITaskWorkspace.ActivePromptId => Settings.ReadActivePromptId();

    bool ITaskWorkspace.CanRunTask(string model) =>
        ReadChatModels(model).Configuration is { } config && (model.Length == 0 || config.Model == model);

    Task<IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>> ITaskWorkspace.ReadTaskPreviewsAsync(
        AutomationHistory[] history) => Task.Run(() => Store.ReadTaskPreviews(history.Select(entry => entry.ConversationId)));

    public AutomationStore Automation { get; }

    public string? TaskSource(StoredConversation chat) => automation.Catalog.TaskSource(chat);
    internal bool IsChat(StoredConversation chat) => automation.Catalog.IsChat(chat);
    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null) =>
        automation.Catalog.ReadRemoteSessions(token, page, ids);

    public IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false,
        int? limit = null) => automation.Catalog.ReadChatCatalog(creationOrder, requireContent, limit);

    public string? AutomationError => automation.Scheduler.AutomationError;
    public event Action<AutomationFailure>? AutomationFailed
    {
        add => automation.Scheduler.AutomationFailed += value;
        remove => automation.Scheduler.AutomationFailed -= value;
    }

    internal Task TickAutomationAsync() => automation.Scheduler.TickAutomationAsync();

    public void RegisterAutomationProvider(OpenAiChatConfiguration configuration) =>
        automation.RegisterAutomationProvider(configuration);

    public event Action<string>? LoopChanged
    {
        add => automation.LoopChanged += value;
        remove => automation.LoopChanged -= value;
    }

    public ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles = 10, string? prompt = null) =>
        automation.StartLoop(conversationId, intervalSeconds, maxCycles, prompt);
    public void StopLoop(string conversationId) => automation.StopLoop(conversationId);

    public Task<string?> RunTaskNowAsync(string taskId) => automation.RunTaskNowAsync(taskId);
    public Task<string?> RunTaskNowAsync(ScheduledAgentTask task) => automation.RunTaskNowAsync(task);
}
