using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

internal sealed class TaskNavigation(
    ITaskWorkspace workspace, IToolSettingsHost surface, Func<DesktopSettingsPage?> tasksPage,
    Func<string?, Func<string?, Task>, Task> selectPrompt, Action closeSettings,
    Func<StoredConversation, Task> openChat, Func<StoredConversation, Task> deleteChat)
{
    internal ScheduledAgentTask? Find(string id) =>
        workspace.Automation.Tasks.FirstOrDefault(item => item.Id == id);

    internal void Render()
    {
        if (tasksPage() is { } page)
            new ScheduledTaskList(workspace, surface, this, page).Render();
    }

    internal void Edit(ScheduledAgentTask? task)
    {
        if (tasksPage() is { } page && surface.IsCurrent(page))
            new TaskEditor(workspace, surface, this).Open(task);
    }

    internal Task SelectPromptAsync(string? selected, Func<string?, Task> apply) =>
        selectPrompt(selected, apply);

    internal Task OpenHistoryAsync(StoredConversation conversation)
    {
        closeSettings();
        return openChat(conversation);
    }

    internal Task DeleteHistoryAsync(StoredConversation conversation) => deleteChat(conversation);
}
