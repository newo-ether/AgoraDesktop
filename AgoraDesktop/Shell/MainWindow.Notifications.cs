using System;
using System.Threading.Tasks;
using Agora.Runtime;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly IDesktopNotifications? _notifications;

    private bool ReadingChat(string id) => IsActive && WindowState != WindowState.Minimized &&
        _conversationId == id && _settingsNavigation == null;

    private void ClearVisibleNotification()
    {
        if (!_windowClosed && ReadingChat(_conversationId)) _notifications?.Clear(_conversationId);
    }

    private void OnReplyFinished(string id, bool first, RunStatus status)
    {
        bool inCallAtCompletion = _runtime.IsVoiceCall(id);
        Dispatcher.UIThread.Post(async () =>
        {
            if (_windowClosed) return;
            try
            {
                var chat = await Task.Run(() => _runtime.Store.ReadChatHeader(id));
                if (_windowClosed || chat == null || SqliteConversationStore.AgentParent(chat) != null) return;
                bool task = _runtime.TaskSource(chat) != null;
                bool completed = status == RunStatus.Completed;
                if (first && completed && _runtime.AutoGenerateTitle)
                    _ = GenerateDrawerTitleAsync(id, automatic: true);
                if (ReadingChat(id)) ClearVisibleNotification();
                else if (_runtime.ShouldNotifyCompletion(id, task, completed, inCallAtCompletion))
                    _notifications?.Show(id, Get(task ? completed ? "Task completed" : "Task failed" : "Response ready"));
            }
            catch (Exception) when (_windowClosed || _closingRuntime) { }
            catch (Exception) { Notice(Get("Storage unavailable")); }
        });
    }

    private void RenderNotifications()
    {
        if (_settingsPage is not { } page || _settingsDestination != "notifications") return;
        page.Body.Children.Clear();
        Control Toggle(string key, string title, string summary, string icon, Func<bool> read) =>
            Page.Switch("Setting" + key, title, summary, icon, read, () =>
            {
                try
                {
                    bool next = !read();
                    _runtime.Settings.Update(settings => settings[key] = next);
                    RenderNotifications();
                }
                catch (Exception error) { Notice(error.Message); }
            }, independentSwitch: true);
        page.Body.Children.Add(Page.Group(DesktopPlatform.Current.NotificationsHeading,
            Toggle("notifyReplies", "Replies", "Notify when a response is ready", NotificationIcon, () => _runtime.NotifyReplies),
            Toggle("notifyTasks", "Tasks", "Notify when a task finishes or fails", RoundedIcons.History, () => _runtime.NotifyTasks)));
    }
}
