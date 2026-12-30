using static AgoraDesktop.UiTests.ModelContextTests;
using System.Collections.Concurrent;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ProviderWaitTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal sealed class PausedVault : IProviderKeyVault
    {
        public sealed class Barrier(bool writing, string prefix) : IDisposable
        {
            private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Writing => writing;
            public string Prefix => prefix;
            public Task Entered => entered.Task;
            public void Block()
            {
                entered.TrySetResult();
                if (!release.Task.Wait(Limit)) throw new TimeoutException("No vault release");
            }
            public void Dispose() => release.TrySetResult();
        }

        private Barrier? pause;
        public Barrier Pause(bool writing = false, string prefix = "OpenAI")
        {
            var next = new Barrier(writing, prefix);
            if (Interlocked.CompareExchange(ref pause, next, null) != null)
                throw new InvalidOperationException("Overlapping waits");
            return next;
        }

        public bool Saved => keys.GetValueOrDefault("OpenAI") == "test-new-key";
        private readonly ConcurrentDictionary<string, string> keys = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> stages = new();
        private readonly ConcurrentDictionary<string, byte> blocked = new();
        private volatile string stage = "";
        public void Stage(string name) => stage = name;
        public void Verify()
        {
            Console.WriteLine("Observed credential stages " + string.Join(", ", stages.Keys.Order()));
            Check(new[] { "startup", "chat", "default", "toggle", "voice read", "voice save", "catalog", "open", "edit key", "save", "shutdown" }.All(stages.ContainsKey),
                "All credential paths exercised");
            Check(blocked.IsEmpty, "All credential waits dispatch UI work" +
                (blocked.IsEmpty ? "" : " (blocked " + string.Join(", ", blocked.Keys.Order()) + ")"));
        }

        private void Visit(string provider, bool writing)
        {
            var gate = Volatile.Read(ref pause);
            if (gate != null && writing == gate.Writing && provider.StartsWith(gate.Prefix, StringComparison.Ordinal) &&
                Interlocked.CompareExchange(ref pause, null, gate) == gate) gate.Block();
            string label = stage;
            if (label.Length == 0) return;
            bool onUI = Dispatcher.UIThread.CheckAccess();
            if (onUI) blocked.TryAdd(label, 0);
            if (!stages.TryAdd(label, 0)) return;
            var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() => acknowledged.SetResult());
            // The callback releases the waiter, the timeout only recovers the red fixture.
            if (!acknowledged.Task.Wait(onUI ? TimeSpan.FromMilliseconds(500) : Limit)) blocked.TryAdd(label, 0);
            Console.WriteLine($"Credential stage {label} UI={onUI} dispatched={acknowledged.Task.IsCompleted}");
        }

        public volatile bool FailReads;
        public string? Get(string provider)
        {
            Visit(provider, false);
            if (FailReads) throw new InvalidOperationException("Synthetic credential read failure");
            return keys.GetValueOrDefault(provider);
        }
        public void Set(string provider, string? key)
        {
            Visit(provider, true);
            if (key == null) keys.TryRemove(provider, out _);
            else keys[provider] = key;
        }
        public void Delete(string provider) => Set(provider, null);
    }

    public static async Task CheckProviderWaitsAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var directory = Directory.CreateTempSubdirectory("ProviderWait-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var vault = new PausedVault();
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client, providerVault: vault);
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [Fetched.Model, Unknown.Model]);
            runtime.SetEnabledModels([Fetched, Unknown]);
            runtime.SelectProviderModel(Fetched);
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = "en";
                root["reduceMotion"] = true;
                root["desktopAutoUpdateCheck"] = false;
            });
            vault.Stage("startup");
            var host = new MainWindow(runtime)
            {
                Width = 1280, Height = 760, ShowInTaskbar = false, ShowActivated = false
            };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new ProviderWaitTests(host, provider);
                await test.ContextLabelAsync("125K");
                await test.CheckModelWaitsAsync(runtime, vault);
                Check(provider.Requests == 0, "Credentials remain inside the synthetic provider fixture");
                vault.Verify();
            }
            finally
            {
                vault.Stage("");
                await host.CloseRuntimeAsync();
                host.Close();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task CheckModelWaitsAsync(DesktopRuntime runtime, PausedVault vault)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        vault.Stage("chat");
        window.StartNewChat();
        if (!Find<Border>("Drawer").IsHitTestVisible) Click("DrawerToggle");
        await UntilAsync(() => Find<Button>("SettingsButton").IsEffectivelyVisible, "provider waits settings available");
        Click("SettingsButton");
        await UntilAsync(() => Ready() && Lookup<Button>("SettingsNavmodels") is { IsEffectivelyVisible: true }, "model navigation available");
        Click("SettingsNavmodels");
        await UntilAsync(() => Ready() && Lookup<Button>("SettingsModelDefault") is { IsLoaded: true }, "default loaded");
        Click("SettingsModelDefault");
        const string choice = "DefaultModelChoiceOpenAIfixtureunknown";
        await UntilAsync(() => Lookup<RadioButton>(choice) is { IsLoaded: true } &&
            Find<Border>("PageDialogSurface").Opacity > .99, "choose default");
        vault.Stage("default");
        Find<RadioButton>(choice).IsChecked = true;
        await UntilAsync(() => Lookup<Border>("PageDialogSurface") == null &&
            runtime.ActiveConfiguration?.ApiModel == Unknown.Model, "default committed");
        Click("SettingsModelGroupautoOpenAI");
        MaterialCheckBox? Box(string action) => window.GetVisualDescendants().OfType<MaterialCheckBox>()
            .FirstOrDefault(box => box.IsLoaded && box.IsEffectivelyVisible &&
                AutomationProperties.GetName(box) == UiText.Format(action + " %1$s", "OpenAI " + Unknown.Model));
        await UntilAsync(() => Box("Disable") != null, "active checkbox visible");
        vault.Stage("toggle");
        Box("Disable")!.IsChecked = false;
        await UntilAsync(() => Box("Enable") != null && runtime.ActiveConfiguration?.ApiModel == Fetched.Model,
            "row and replacement default agree");
        await ContextLabelAsync("125K");
        var row = Box("Enable")!;
        vault.Stage("rapid");
        var writes = ((ISettingsSurface)window).Writes;
        using (var hold = vault.Pause())
        {
            row.Focus();
            row.IsChecked = true;
            await hold.Entered.WaitAsync(Limit);
            Check(!writes.Pending.IsCompleted && row.IsFocused, "A paused toggle keeps focus and owns a pending write");
            row.IsChecked = false;
            row.IsChecked = true;
            Click("SettingsNavprovider");
            await UntilAsync(() => Ready() && Lookup<Button>("SettingsProviderOpenAI") is { IsLoaded: true }, "leave pending model page");
            Click("SettingsNavmodels");
            await UntilAsync(() => Ready() && Box("Enable") is { IsLoaded: true } fresh && fresh != row, "rebuild from committed models");
        }
        await writes.Pending.WaitAsync(Limit);
        await UntilAsync(() => Box("Disable") != null &&
            ((IModelSettings)runtime).ReadSelection().Enabled.Contains(Unknown), "latest toggle wins and updates only the current page");
        await CheckVoiceCredentialWaitsAsync(runtime, vault);
        vault.Stage("catalog");
        Click("SettingsNavprovider");
        bool OpenAiReady() => Ready() && Lookup<TextBlock>("SettingsProviderOpenAIDescription") is { IsLoaded: true } description &&
            description.Text != UiText.Get("Loading…");
        await UntilAsync(OpenAiReady, "provider status resolved");
        vault.Stage("old editor");
        using (var hold = vault.Pause())
        {
            Click("SettingsProviderOpenAI");
            await hold.Entered.WaitAsync(Limit);
            Click("SettingsNavmodels");
            await UntilAsync(() => Ready() && Box("Disable") != null, "late credential read cannot hold the old page open");
        }
        Click("SettingsNavprovider");
        await UntilAsync(OpenAiReady, "current provider page survives the previous editor read");
        vault.Stage("open");
        Click("SettingsProviderOpenAI");
        await UntilAsync(() => Ready() && Lookup<Button>("ProviderEditorKey0") is { IsLoaded: true }, "editor opened");
        vault.Stage("edit key");
        var keyOptions = Find<Button>("ProviderEditorKey0").GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == UiText.Get("Key options"));
        keyOptions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ClickMenuItem(await MenuAsync("key options"), "ProviderEditorKeyEdit0");
        await UntilAsync(() => Lookup<TextBox>("ProviderKeySecret") is { IsLoaded: true, Text: "test-only-fake-key" },
            "explicit key edit reads the fixture and retains its target");
        var secret = Find<TextBox>("ProviderKeySecret");
        Click("CancelProviderKey");
        await UntilAsync(() => !secret.IsLoaded && secret.Text == "", "cancel clears the read secret");
        vault.Stage("save");
        Click("ProviderEditorSave");
        await UntilAsync(OpenAiReady, "editor saved");
        Click("SettingsProviderOpenAI");
        await UntilAsync(() => Ready() && Lookup<Button>("ProviderEditorKey0") is { IsLoaded: true }, "editor reopened");
        Click("ProviderEditorAddKey");
        await UntilAsync(() => Lookup<TextBox>("ProviderKeySecret") is { IsLoaded: true }, "add key dialog");
        Find<TextBox>("ProviderKeyName").Text = "Second";
        Find<TextBox>("ProviderKeySecret").Text = "test-new-key";
        Click("ConfirmProviderKey");
        await UntilAsync(() => Lookup<Button>("ProviderEditorKey1") is { IsLoaded: true }, "new masked choice loaded");
        Click("ProviderEditorKey1");
        vault.Stage("shutdown");
        Task close;
        using (var hold = vault.Pause(writing: true))
        {
            Click("ProviderEditorSave");
            await hold.Entered.WaitAsync(Limit);
            Check(!Find<Button>("ProviderEditorSave").IsEffectivelyEnabled && !writes.Pending.IsCompleted,
                "An accepted edit freezes the draft and prevents a second save");
            close = window.CloseRuntimeAsync();
            Check(!close.IsCompleted && ReferenceEquals(close, window.CloseRuntimeAsync()),
                "Both exit requests wait for the accepted vault write");
        }
        await close.WaitAsync(Limit);
        Check(vault.Saved && writes.Pending.IsCompletedSuccessfully, "Editor detachment during exit preserves the committed key");
    }

    private async Task CheckVoiceCredentialWaitsAsync(DesktopRuntime runtime, PausedVault vault)
    {
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        async Task OpenAsync()
        {
            Click("SettingsNavvoice");
            await UntilAsync(() => Ready() && Lookup<Button>("VoiceInput") is { IsLoaded: true }, "Voice settings ready");
            Click("VoiceInput");
            await UntilAsync(() => Ready() && Lookup<Button>("AddVoice") is { IsLoaded: true }, "Recognizer list ready");
            Click("AddVoice");
            await UntilAsync(() => Lookup<Button>("VoiceTypeCLOUD") is { IsLoaded: true }, "Cloud recognizer choice available");
            Click("VoiceTypeCLOUD");
        }
        var writes = ((ISettingsSurface)window).Writes;
        vault.Stage("voice read");
        using (var hold = vault.Pause())
        {
            await OpenAsync();
            await hold.Entered.WaitAsync(Limit);
            await UntilAsync(() => Ready() && Lookup<Button>("VoiceSave") is { IsEnabled: false }, "Voice lookup disables only the pending form");
            Click("SettingsNavmodels");
            await UntilAsync(() => Ready() && Lookup<Button>("SettingsModelDefault") is { IsLoaded: true }, "Leave during a credential lookup");
        }
        await writes.Pending.WaitAsync(Limit);
        Check(runtime.ReadVoice(false).Profiles.Length == 0, "A detached credential lookup writes nothing");
        await OpenAsync();
        await UntilAsync(() => Ready() && Lookup<Button>("VoiceSave") is { IsEnabled: true } &&
            Lookup<TextBox>("VoiceLabel") is { IsLoaded: true }, "Voice preset and saved key are available");
        Find<TextBox>("VoiceLabel").Text = "Synthetic cloud";
        vault.Stage("voice save");
        using (var hold = vault.Pause(writing: true, prefix: "voice-stt-"))
        {
            Click("VoiceSave");
            await hold.Entered.WaitAsync(Limit);
            var save = Find<Button>("VoiceSave");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!save.IsEnabled && !writes.Pending.IsCompleted && runtime.ReadVoice(false).Profiles.Length == 0,
                "The first voice save owns the pending credential write and rejects a second click");
        }
        await writes.Pending.WaitAsync(Limit);
        await UntilAsync(() => Ready() && Lookup<Button>("AddVoice") is { IsLoaded: true }, "Voice save returns to the list");
        Check(runtime.ReadVoice(false).Profiles is [{ Name: "Synthetic cloud" }], "One accepted save creates exactly one profile");
    }
}
