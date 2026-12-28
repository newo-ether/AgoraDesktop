using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private sealed class RecordingAlerts : IDesktopNotifications
    {
        public readonly Dictionary<string, string> Visible = new();
        public int Shown { get; private set; }
        public void Show(string chat, string message) { Shown++; Visible[chat] = message; }
        public void Clear(string chat) => Visible.Remove(chat);
    }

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
            var window = new MainWindow(runtime, native) { Width = width, MinWidth = width, Height = SettingsTestHeight(width) };
            desktop.MainWindow = window;
            window.Show();
            try { await new WindowTests(window, provider).NotificationPageAsync(runtime, native, narrow); }
            finally { window.Close(); }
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
    }
}
