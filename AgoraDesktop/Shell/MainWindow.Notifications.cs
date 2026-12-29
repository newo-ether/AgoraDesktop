using System;
using System.Threading.Tasks;
using Agora.Runtime;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly DesktopChatAlerts? _notifications;

    private bool ReadingChat(string id) => IsVisible && IsActive && WindowState != WindowState.Minimized &&
        _conversationId == id && _settingsNavigation == null;

    private void ClearVisibleNotification()
    {
        if (!_windowClosed && ReadingChat(_conversationId)) _notifications?.Clear(_conversationId);
    }

    private void OnReplyFinished(ChatReply reply)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_windowClosed || _closingRuntime) return;
            try
            {
                var (id, first, status, _, inCallAtCompletion) = reply;
                var classification = await _presentation.ClassifyReplyAsync(reply);
                if (_windowClosed || _closingRuntime || classification is not { } task) return;
                bool completed = status == RunStatus.Completed;
                if (first && completed && _runtime.AutoGenerateTitle)
                    _ = GenerateDrawerTitleAsync(id, automatic: true);
                _notifications?.Completed(id, task, completed, inCallAtCompletion);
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
                    if (!next) _notifications?.Mute(task: key == "notifyTasks");
                }
                catch (Exception error) { Notice(error.Message); }
            }, independentSwitch: true);
        page.Body.Children.Add(Page.Group("Notify me about",
            Toggle("notifyReplies", "Local chats", "Approvals, questions and responses in chats on this device",
                SettingsSymbols.ChatBubbleOutline, () => _runtime.NotifyReplies),
            Toggle("notifyTasks", "Tasks", "Alerts from scheduled tasks and loops", RoundedIcons.Repeat, () => _runtime.NotifyTasks)));
    }
}
