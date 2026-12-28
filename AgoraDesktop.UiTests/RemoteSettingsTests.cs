using Agora.Execution;
using Agora.Storage;
using Agora.Execution.FiloManagement;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private sealed class RecordingManager : IFiloManager
    {
        private static readonly string First = new('a', 40);
        private static readonly string Second = new('b', 40);
        public TaskCompletionSource Initial { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Commands;
        public DateTimeOffset? RetryAt;
        public FiloStatus Status = new(FiloState.NotInstalled, "", []);
        public async Task<FiloStatus> StatusAsync(CancellationToken token)
        {
            await Initial.Task.WaitAsync(token);
            return Status;
        }
        public Task<FiloPlan?> PrepareAsync(FiloStatus expected, FiloAction action, CancellationToken token)
        {
            if (action == FiloAction.Upgrade && RetryAt is { } retry)
                throw new FiloRateLimitException(System.Net.HttpStatusCode.TooManyRequests, retry);
            string revision = action switch
            {
                FiloAction.Install => First, FiloAction.Upgrade => Second, _ => expected.Revision
            };
            return Task.FromResult<FiloPlan?>(new(action, expected, new([], revision, new HashSet<string>()), FiloClients.Order));
        }
        public async Task<FiloStatus> ApplyAsync(FiloPlan plan, IReadOnlyList<string> clients)
        {
            Commands++;
            await Task.Yield();
            return Status = new(plan.Action switch
            {
                FiloAction.Stop => FiloState.Stopped,
                FiloAction.Uninstall => FiloState.NotInstalled,
                _ => FiloState.Running
            }, plan.Target, clients);
        }
        public Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel) =>
            Task.FromResult(new FiloPairing("0.0.0.0", 7435, new('c', 64)));
    }

    internal static async Task CheckRemoteSettingsAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-RemoteTest-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            runtime.Settings.Update(root =>
            {
                root["themeMode"] = width == 480 ? "DARK" : "LIGHT";
                root["appLanguage"] = width == 480 ? "zh" : "en";
                root["desktopAutoUpdateCheck"] = false;
            });
            var service = new RecordingManager();
            var window = new MainWindow(runtime) { Width = width, MinWidth = width, Height = 720, RemoteServiceManager = service };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                if (width == 1280 && OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("AGORA_XVFB_FIXTURE") == "1")
                    await CheckPrivateClipboardAsync(window);
                var tests = new WindowTests(window, provider);
                await tests.RemotePageAsync(service, width == 480);
            }
            finally { window.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private async Task RemotePageAsync(RecordingManager service, bool narrow)
    {
        async Task ButtonAsync(string id)
        {
            await UntilAsync(() => Lookup<Button>(id) is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Bounds.Height: > 0 },
                "Filo button " + id);
        }
        async Task Next(string id)
        {
            await ButtonAsync(id);
            Click(id);
        }
        await Next("SettingsButton");
        await Next(narrow ? "SettingsHomeremote" : "SettingsNavremote");
        await UntilAsync(() => Lookup<WebCircularProgress>("FiloProgress") != null, "service discovery spinner");
        service.Initial.SetResult();
        await Next("FiloInstall");
        await ButtonAsync("ApplyFilo");
        Check(Lookup<Border>("FiloStatus") != null && Lookup<Button>("FiloInstall") != null
            && Lookup<WebCircularProgress>("FiloActionProgress")?.IsEffectivelyVisible != true,
            "installation dialog keeps the status page behind it without a spinner");
        var boxes = Find<WebPageDialog>("PageDialogLayer").GetVisualDescendants().OfType<MaterialCheckBox>().ToArray();
        var terminal = boxes.Single(x => (string?)x.Tag == "opencode");
        Check(terminal.IsChecked == false && terminal.Content?.ToString() == "OpenCode CLI" &&
            boxes.All(x => (string?)x.Tag != "opencode-admin") &&
            FiloClients.Canonical(["opencode-admin", "opencode"]).SequenceEqual(["opencode"]),
            "one native terminal choice covers regular, elevated and SSH logins");
        var systemService = boxes.Single(x => (string?)x.Tag == "deepseek-service");
        Check(systemService.IsChecked == false && systemService.Content?.ToString()?.Contains("LocalSystem", StringComparison.Ordinal) == true,
            "system identity is visible and only selected explicitly");
        Check(boxes.Length == FiloClients.Order.Length && boxes.Count(x => x.IsChecked == true) == 1 &&
            (string?)boxes[0].Tag == "agora-desktop", "one-click installation defaults only to Agora Desktop");
        boxes[0].IsChecked = false;
        Check(!Find<Button>("ApplyFilo").IsEnabled, "empty client set cannot be submitted");
        boxes[0].IsChecked = true;
        boxes[2].IsChecked = true;
        await Next("CancelFilo");
        await ButtonAsync("FiloInstall");
        Check(service.Commands == 0, "cancelled install never invokes installer");
        await Next("FiloInstall");
        await Next("ApplyFilo");
        await Next("FiloConfigure");
        await UntilAsync(() => Lookup<MaterialCheckBox>("FiloClient2") is { IsLoaded: true }, "client settings are editable");
        Check(!Find<Button>("ApplyFilo").IsEnabled, "unchanged selection does not restart service");
        Find<MaterialCheckBox>("FiloClient2").IsChecked = true;
        await Next("ApplyFilo");
        await Next("FiloPair");
        await ButtonAsync("CloseFiloPairing");
        var key = Find<SelectableTextBlock>("FiloToken");
        Check(key.Text?.Length == 64 && key.Bounds.Width < window.Bounds.Width, "pairing value fits the protected dialog");
        Click("CloseFiloPairing");
        await UntilAsync(() => key.Text == "" && Lookup<Control>("FiloToken") == null, "pairing cleared on dismissal");
        var retry = DateTimeOffset.Now.AddMinutes(3);
        service.RetryAt = retry;
        await Next("FiloUpgrade");
        await UntilAsync(() => Lookup<Border>("FiloNotice") is { IsLoaded: true }, "quota notice");
        var text = Find<Border>("FiloNotice").GetVisualDescendants().OfType<TextBlock>()
            .Select(x => x.Text).First(s => s?.Contains("GitHub", StringComparison.Ordinal) == true);
        Check(text!.Contains(retry.ToString("G", System.Globalization.CultureInfo.CurrentCulture), StringComparison.Ordinal)
            && service.Status.State == FiloState.Running && Lookup<Button>("FiloRestart") != null,
            "rate limit shows local retry time and keeps service controls");
        service.RetryAt = null;
        await Next("FiloUpgrade");
        await Next("ApplyFilo");
        await Next("FiloRestart");
        await Next("ApplyFilo");
        await Next("FiloStop");
        await Next("ApplyFilo");
        await ButtonAsync("FiloStart");
        Check(Lookup<Button>("FiloPair") == null && service.Status.Clients.SequenceEqual(["agora-desktop", "codex-cli"]),
            "stop conceals pairing while preserving upgraded clients");
        await Next("FiloStart");
        await Next("ApplyFilo");
        await Next("FiloUninstall");
        await Next("CancelFilo");
        await Next("FiloUninstall");
        await Next("ApplyFilo");
        await ButtonAsync("FiloInstall");
        Check(service.Commands == 7, "only confirmed operations dispatched once");
    }
}
