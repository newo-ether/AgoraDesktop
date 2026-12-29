using System;
using System.Threading.Tasks;
using Agora.Storage;

namespace AgoraDesktop;

internal interface ITaskHost : IToolSettingsHost
{
    Task SelectPromptAsync(string? selected, Func<string?, Task> apply);
    Task OpenHistoryAsync(StoredConversation conversation);
    Task DeleteHistoryAsync(StoredConversation conversation);
}

public partial class MainWindow : ITaskHost
{
    private void RenderTasks()
    {
        if (_settingsPage is { } page && _settingsDestination == "tasks")
            new ScheduledTaskList(_runtime, this, page).Render();
    }

    private void EditTask(ScheduledAgentTask task)
    {
        if (_settingsPage is { } page && _settingsDestination == "tasks" && ((ISettingsSurface)this).IsCurrent(page))
            new TaskEditor(_runtime, this).Open(task);
    }

    Task ITaskHost.SelectPromptAsync(string? selected, Func<string?, Task> apply) =>
        SystemPromptSelectorAsync(selected, apply);

    Task ITaskHost.OpenHistoryAsync(StoredConversation conversation)
    {
        CloseSettings();
        return OpenConversationAsync(conversation);
    }

    Task ITaskHost.DeleteHistoryAsync(StoredConversation conversation) => DeleteConversationAsync(conversation);
}
