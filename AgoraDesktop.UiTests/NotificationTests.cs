using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class RecordingAlerts : IDesktopNotifications
{
    public readonly Dictionary<string, string> Visible = new();
    public int Shown { get; private set; }
    public void Show(string chat, string message) { Shown++; Visible[chat] = message; }
    public void Clear(string chat) => Visible.Remove(chat);
}

internal sealed class NotificationTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal static async Task CheckNotificationsAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var directory = Directory.CreateTempSubdirectory("Agora-Notifications-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            bool narrow = width < 840;
            runtime.Settings.Update(settings =>
            {
                settings["appLanguage"] = narrow ? "zh" : "en";
                settings["themeMode"] = narrow ? "DARK" : "LIGHT";
                settings["desktopAutoUpdateCheck"] = false;
            });
            var native = new RecordingAlerts();
            var window = new MainWindow(runtime, native)
            {
                Width = width, MinWidth = width, Height = SettingsTestHeight(width), ShowInTaskbar = false, ShowActivated = false
            };
            desktop.MainWindow = window;
            window.Show();
            try { await new NotificationTests(window, provider).NotificationPageAsync(runtime, native, narrow); }
            finally { await window.CloseRuntimeAsync(); window.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task NotificationPageAsync(DesktopRuntime runtime, RecordingAlerts native, bool narrow)
    {
        await UntilAsync(() => Lookup<Button>("SettingsButton") is { IsEffectivelyVisible: true }, "window loaded");
        Click("SettingsButton");
        string nav = narrow ? "SettingsHomenotifications" : "SettingsNavnotifications";
        await UntilAsync(() => Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "notifications entry");
        Click(nav);
        const string chats = "SettingnotifyReplies", tasks = "SettingnotifyTasks";
        await UntilAsync(() => Lookup<ToggleButton>(tasks) is { IsLoaded: true, Bounds.Height: > 0 } &&
            !Find<DesktopSettingsNavigation>("SettingsNavigation").IsTransitioning, "notification rows");
        var local = Find<ToggleButton>(chats);
        var group = local.Parent as StackPanel;
        Check(group?.Children.OfType<ToggleButton>().Count() == 2 && local.IsChecked == true &&
            Find<ToggleButton>(tasks).IsChecked == true, "only local chats and tasks, enabled by default");
        Check(local.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == UiText.Get("Local chats")),
            "localized chat category");
        await Snapshot("notifications");
        using var args = JsonDocument.Parse("""{"question":"private text","blocking":false}""");
        async Task<string> Ask(string chat, bool automation = false)
        {
            await runtime.Questions.AskAsync(chat, args.RootElement, _ => Task.CompletedTask,
                CancellationToken.None, automation: automation);
            return runtime.Questions.Requests.Last().Id;
        }
        async Task Skip(string id) => Check(await runtime.Questions.SubmitAsync(id, [new UserAnswer([], null, false)]),
            "pending question can still be resolved");
        string question = await Ask("a");
        await UntilAsync(() => native.Visible.GetValueOrDefault("a") == UiText.Get("Question from Agora"), "question toast");
        var approval = runtime.ShellConfirmation.ConfirmAsync("a", "private server", "private command", CancellationToken.None);
        await UntilAsync(() => native.Visible.GetValueOrDefault("a") == UiText.Get("Waiting for approval"), "approval toast");
        string loop = await Ask("b", true);
        await UntilAsync(() => native.Visible.Count == 2, "task question independent of chat");
        Check(native.Shown == 3 && native.Visible.Values.All(text => !text.Contains("private")),
            "controller snapshots do not repeat prompts or leak their text");
        runtime.ShellConfirmation.Resolve(runtime.ShellConfirmation.Pending!.Id, false);
        Check(!await approval, "notification never takes an approval decision");
        await UntilAsync(() => native.Visible["a"] == UiText.Get("Question from Agora"), "earlier question still pending");
        Click(chats);
        Check(!runtime.NotifyReplies && runtime.NotifyTasks && native.Visible.Keys.SequenceEqual(["b"]),
            "muting local alerts preserves scheduled prompts");
        Click(chats);
        await Skip(loop);
        await UntilAsync(() => native.Visible.Count == 0, "no resurrection after re-enabling");
        await Skip(question);
        Click(tasks);
        string muted = await Ask("c", true);
        string manual = await Ask("c");
        await UntilAsync(() => native.Visible.ContainsKey("c"), "manual chat can notify beside muted loop");
        await Skip(manual);
        await UntilAsync(() => native.Visible.Count == 0, "delayed loop question retains its category");
        await Skip(muted);
        Click(tasks);
        var direct = new DesktopChatAlerts(runtime, native, id => id == "open");
        direct.Completed("open", false, true, false);
        direct.Completed("calling", false, true, true);
        direct.Completed("chat", false, true, false);
        direct.Completed("failed-task", true, false, false);
        Check(native.Visible.Count == 2 && native.Visible["chat"] == UiText.Get("Response ready") &&
            native.Visible["failed-task"] == UiText.Get("Task failed"), "only background completions outside calls");
        direct.Clear("chat");
        direct.Mute(true);
        Check(native.Visible.Count == 0, "read chat and disabled task remove their notifications");

        // Simulate another editor revoking each preference after the row was
        // rendered. The first click still asks for "off", never a fresh grant.
        var scheduled = Find<ToggleButton>(tasks);
        var chatPrompt = await Ask("concurrent-chat");
        var taskPrompt = await Ask("concurrent-task", true);
        await UntilAsync(() => native.Visible.Count == 2, "both notification categories are active before external changes");
        runtime.Settings.Update(root =>
        {
            root["notifyReplies"] = false;
            root["futureNotificationOption"] = "preserve";
        });
        var chatOff = runtime.Settings.Read();
        Click(chats);
        bool repliesSafe = runtime.Settings.IsCurrent(chatOff) && !runtime.NotifyReplies && runtime.NotifyTasks &&
            local.IsChecked == false && native.Visible.Keys.SequenceEqual(["concurrent-task"]);
        runtime.Settings.Update(root => root["notifyTasks"] = false);
        var tasksOff = runtime.Settings.Read();
        Click(tasks);
        bool tasksSafe = runtime.Settings.IsCurrent(tasksOff) && !runtime.NotifyTasks &&
            scheduled.IsChecked == false && native.Visible.Count == 0;
        await Skip(chatPrompt);
        await Skip(taskPrompt);
        await UntilAsync(() => native.Visible.Count == 0, "resolved prompts are cleared");
        if (local.IsChecked == false) Click(chats);
        if (scheduled.IsChecked == false) Click(tasks);
        Check(runtime.NotifyReplies && runtime.NotifyTasks &&
            runtime.Settings.Read().Element.GetProperty("futureNotificationOption").GetString() == "preserve",
            "fresh clicks can enable both categories and preserve unrelated settings");

        var leaveChat = await Ask("leaving-chat");
        var leaveTask = await Ask("leaving-task", true);
        await UntilAsync(() => native.Visible.Count == 2, "both prompts visible before leaving notifications");
        var beforeLeaving = runtime.Settings.Read();
        Click(narrow ? "SettingsBack" : "SettingsNavBack");
        void LateClick(ToggleButton row) => row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        LateClick(local);
        bool leavingSafe = runtime.Settings.IsCurrent(beforeLeaving) && native.Visible.Count == 2;
        await UntilAsync(() => !local.IsLoaded && !scheduled.IsLoaded, "notification controls detached");
        var afterLeaving = runtime.Settings.Read();
        LateClick(scheduled);
        bool detachedSafe = runtime.Settings.IsCurrent(afterLeaving) && native.Visible.Count == 2;
        await Skip(leaveChat);
        await Skip(leaveTask);
        Check(repliesSafe && tasksSafe && leavingSafe && detachedSafe,
            $"Notification permissions survive stale clicks: replies={repliesSafe}, tasks={tasksSafe}, leaving={leavingSafe}, detached={detachedSafe}");
    }
}
