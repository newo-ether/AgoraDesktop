using System.Net;
using Agora.Execution;
using Agora.Storage;
using Agora.Execution.FiloManagement;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class RemoteSettingsTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal sealed class RecordingManager : IFiloManager
    {
        private static readonly string First = new('a', 40);
        private static readonly string Second = new('b', 40);
        public TaskCompletionSource Initial { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Refresh;
        public TaskCompletionSource? ApplyGate;
        public int Reads;
        public bool FailReads;
        public int Commands;
        public string? Tunnel;
        public string BindAddress = "192.168.1.42";
        public DateTimeOffset? RetryAt;
        public bool UpToDate;
        public FiloStatus Status = new(FiloState.NotInstalled, "", []);
        public async Task<FiloStatus> StatusAsync(CancellationToken token)
        {
            Reads++;
            await Initial.Task.WaitAsync(token);
            if (Refresh != null) await Refresh.Task.WaitAsync(token);
            if (FailReads) throw new IOException();
            return Status;
        }
        public Task<FiloPlan?> PrepareAsync(FiloStatus expected, FiloAction action, CancellationToken token)
        {
            if (action == FiloAction.Upgrade && RetryAt is { } retry)
                throw new FiloRateLimitException(System.Net.HttpStatusCode.TooManyRequests, retry);
            if (action == FiloAction.Upgrade && UpToDate) return Task.FromResult<FiloPlan?>(null);
            string revision = action switch
            {
                FiloAction.Install => First, FiloAction.Upgrade => Second, _ => expected.Revision
            };
            return Task.FromResult<FiloPlan?>(new(action, expected, new([], revision, new HashSet<string>()), FiloClients.Order));
        }
        public async Task<FiloStatus> ApplyAsync(FiloPlan plan, IReadOnlyList<string> clients)
        {
            Commands++;
            if (ApplyGate is { } gate) await gate.Task;
            await Task.Yield();
            return Status = new(plan.Action switch
            {
                FiloAction.Stop => FiloState.Stopped,
                FiloAction.Uninstall => FiloState.NotInstalled,
                _ => FiloState.Running
            }, plan.Target, clients);
        }
        public Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel) =>
            Task.FromResult(new FiloPairing(BindAddress, 7435, new('c', 64), Tunnel, Tunnel != null ? "both" : null));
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
                root["themeMode"] = width < 840 ? "DARK" : "LIGHT";
                root["appLanguage"] = width < 840 ? "zh" : "en";
                root["desktopAutoUpdateCheck"] = false;
            });
            var service = new RecordingManager();
            var window = new MainWindow(runtime) { Width = width, MinWidth = width, Height = SettingsTestHeight(width), RemoteServiceManager = service };
            desktop.MainWindow = window;
            window.Show();
            try
            {
                if (width == 1280 && OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("AGORA_XVFB_FIXTURE") == "1")
                    await LinuxClipboardTest.CheckPrivateClipboardAsync(window);
                var tests = new RemoteSettingsTests(window, provider);
                await tests.RemotePageAsync(service, width < 840);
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
            var previous = service.Commands;
            Click(id);
            if (id == "ApplyFilo")
                await UntilAsync(() => service.Commands == previous + 1 &&
                    Lookup<MaterialCircularProgress>("FiloActionProgress") == null && Lookup<MaterialPageDialog>("PageDialogLayer") == null,
                    "confirmed operation completed once");
            if (id == "CancelFilo")
                await UntilAsync(() => Lookup<MaterialPageDialog>("PageDialogLayer") == null, "cancelled dialog is closed");
        }
        await Next("SettingsButton");
        await Next(narrow ? "SettingsHomeremote" : "SettingsNavremote");
        await UntilAsync(() => Lookup<MaterialCircularProgress>("FiloProgress") != null, "service discovery spinner");
        service.Initial.SetResult();
        await Next("FiloInstall");
        await ButtonAsync("ApplyFilo");
        await Snapshot("remote-choices");
        Check(Lookup<Border>("FiloStatus") != null && Lookup<Button>("FiloInstall") != null
            && Lookup<MaterialCircularProgress>("FiloActionProgress")?.IsEffectivelyVisible != true,
            "installation dialog keeps the status page behind it without a spinner");
        var boxes = Find<MaterialPageDialog>("PageDialogLayer").GetVisualDescendants().OfType<MaterialCheckBox>().ToArray();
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
        if (narrow) await Next("ApplyFilo");
        else
        {
            var gate = service.ApplyGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = service.Reads;
            try
            {
                await NextApplyWhileNavigating();
                Check(service.Reads == reads && service.Commands == 1,
                    "Reopened page waits for the confirmed installation before rediscovery");
            }
            finally { gate.TrySetResult(); }
            await UntilAsync(() => service.Status.State == FiloState.Running, "Confirmed install finished");
            await UntilAsync(() => service.Reads > reads, "Reopened page reads service after install");
            await UntilAsync(() => Lookup<MaterialCircularProgress>("FiloProgress") == null, "Reopened page discovery finished");
            await ButtonAsync("FiloConfigure");
            Check(service.Reads == reads + 1 && service.Commands == 1,
                "Navigation preserves the install and rediscovers the finished service once");

            async Task NextApplyWhileNavigating()
            {
                await ButtonAsync("ApplyFilo");
                Click("ApplyFilo");
                await UntilAsync(() => service.Commands == 1 && Lookup<MaterialPageDialog>("PageDialogLayer") == null,
                    "Install accepted before navigation");
                await Next("SettingsNavusage");
                await UntilAsync(() => Lookup<Border>("FiloStatus") == null, "Remote page unmounted");
                await Next("SettingsNavremote");
                await UntilAsync(() => Lookup<MaterialCircularProgress>("FiloProgress") is { IsLoaded: true },
                    "Reopened Remote page displays discovery progress");
            }
        }
        await ButtonAsync("FiloConfigure");
        await Snapshot("remote-running");
        void CheckAgentCount(int count)
        {
            var labels = Find<Button>("FiloConfigure").GetVisualDescendants().OfType<TextBlock>()
                .Select(x => x.Text).Where(x => !string.IsNullOrWhiteSpace(x));
            string expected = narrow ? $"已连接 {count} 个智能体" : count == 1 ? "1 Connected Agent" : $"{count} Connected Agents";
            Check(labels.SequenceEqual([expected]), "single agent count label: " + expected);
        }
        CheckAgentCount(1);
        CheckFiloRows("FiloPair", "FiloConfigure", "FiloRefresh", "FiloRestart", "FiloStop", "FiloUpgrade", "FiloUninstall");
        var remove = Find<Button>("FiloUninstall");
        var title = remove.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == UiText.Get("Uninstall Filo"));
        Check(remove.TryFindResource("Error", remove.ActualThemeVariant, out var error) &&
            error is ISolidColorBrush expected && title.Foreground is ISolidColorBrush ink && ink.Color == expected.Color &&
            Find<TextBlock>("FiloUninstallDescription").Foreground is ISolidColorBrush detail && detail.Color != expected.Color,
            "Uninstall title uses the error color and preserves the muted description");
        await new RemoteRefreshTests(window, provider).CheckRemoteRefreshAsync(service);
        await Next("FiloConfigure");
        await UntilAsync(() => Lookup<MaterialCheckBox>("FiloClient2") is { IsLoaded: true }, "client settings are editable");
        await Snapshot("remote-agents");
        Check(!Find<Button>("ApplyFilo").IsEnabled, "unchanged selection does not restart service");
        Find<MaterialCheckBox>("FiloClient2").IsChecked = true;
        await Next("ApplyFilo");
        await ButtonAsync("FiloConfigure");
        CheckAgentCount(2);
        await Next("FiloPair");
        await ButtonAsync("CloseFiloPairing");
        var key = Find<SelectableTextBlock>("FiloToken");
        var qr = Find<Border>("FiloQr");
        await UntilAsync(() => qr.Child is Image { Bounds.Width: > 0 }, "QR displayed");
        Check(!key.IsVisible && key.Text == "" && Find<TextBlock>("FiloEndpoint").Text == "http://192.168.1.42:7435",
            "pairing starts on the QR code with the service address and hidden token");
        await Snapshot("remote-qr");
        await Next("FiloPairMode");
        await UntilAsync(() => key.IsVisible && key.Bounds.Width > 0, "manual token");
        Check(qr.Child == null && key.Text?.Length == 64 && key.Bounds.Width < window.Bounds.Width,
            "pairing value fits the protected dialog without leaving a second code");
        await Next("FiloPairMode");
        Check(qr.Child != null && key.Text == "", "QR mode clears the displayed token");
        await Next("FiloPairMode");
        Click("CloseFiloPairing");
        await UntilAsync(() => key.Text == "" && qr.Child == null && Lookup<Control>("FiloToken") == null,
            "pairing cleared on dismissal");
        service.Tunnel = "tc" + new string('x', 152);
        await Next("FiloPair");
        await Next("FiloRouteTailcat");
        await UntilAsync(() => Find<Border>("FiloQr").Child is Image { Bounds.Width: > 0 }, "Tailcat QR");
        var label = Find<TextBlock>("FiloEndpoint");
        Check(label.Text!.Contains('•') && !label.Text.Contains(service.Tunnel), "Route is hidden");
        await Snapshot("remote-tailcat");
        await Next("RevealTailcat");
        Check(label.Text == service.Tunnel, "Explicit reveal");
        await Next("CloseFiloPairing");
        await UntilAsync(() => label.Text == "" && Lookup<Control>("FiloToken") == null, "Route cleared");
        service.Tunnel = null;
        service.BindAddress = "127.0.0.1";
        await Next("FiloPair");
        await ButtonAsync("CloseFiloPairing");
        var manualKey = Find<SelectableTextBlock>("FiloToken");
        Check(!Find<Button>("FiloPairMode").IsVisible && Find<Border>("FiloQr").Child == null &&
            manualKey.Text?.Length == 64, "no misleading QR code for a loopback-only service");
        Click("CloseFiloPairing");
        await UntilAsync(() => manualKey.Text == "" && Lookup<Control>("FiloToken") == null, "manual token cleared");
        if (window.Width == 1280 && Environment.GetEnvironmentVariable("AGORA_TEST_PAIRING_FOCUS") == "1")
        {
            service.BindAddress = "192.168.1.42";
            await Next("FiloPair");
            await ButtonAsync("CloseFiloPairing");
            await UntilAsync(() => window.IsActive, "pairing window is active");
            var visibleQr = Find<Border>("FiloQr");
            var focusProbe = new Window { Width = 80, Height = 80, ShowInTaskbar = false, Opacity = 0 };
            try
            {
                focusProbe.Show();
                focusProbe.Activate();
                await UntilAsync(() => !window.IsActive && visibleQr.Child == null && Lookup<Control>("FiloQr") == null,
                    "leaving the window removes the QR code");
            }
            finally { focusProbe.Close(); }
        }
        if (window.Width == 1280 && Environment.GetEnvironmentVariable("AGORA_TEST_PAIRING_EXPIRY") == "1")
        {
            service.BindAddress = "fd11::5";
            await Next("FiloPair");
            await ButtonAsync("CloseFiloPairing");
            var expiring = Find<Border>("FiloQr");
            Check(expiring.Child is Image && Find<TextBlock>("FiloEndpoint").Text == "http://[fd11::5]:7435",
                "IPv6 endpoint uses brackets");
            await Task.Delay(TimeSpan.FromSeconds(57));
            Check(expiring.Child is Image, "code remains visible until expiry");
            await UntilAsync(() => expiring.Child == null && Lookup<Control>("FiloQr") == null,
                "one-minute expiry clears the image and closes the dialog");
        }
        var snackbar = Find<MaterialSnackbar>("SettingsSnackbar");
        var upgrade = Find<Button>("FiloUpgrade");
        var position = upgrade.TranslatePoint(default, window);
        service.UpToDate = true;
        await Next("FiloUpgrade");
        await UntilAsync(() => snackbar.IsShowing &&
            snackbar.Message.Text == UiText.Get("No newer compatible Filo version is available."), "no update snackbar");
        Check(Lookup<Border>("FiloNotice") == null && upgrade.TranslatePoint(default, window) == position,
            "checking updates leaves the service layout in place");
        service.UpToDate = false;
        var retry = DateTimeOffset.Now.AddMinutes(3);
        service.RetryAt = retry;
        await Next("FiloUpgrade");
        await UntilAsync(() => snackbar.IsShowing && snackbar.Message.Text?.Contains("GitHub", StringComparison.Ordinal) == true,
            "quota notice replaces the update snackbar");
        var text = snackbar.Message.Text;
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
        await Snapshot("remote-stopped");
        CheckFiloRows("FiloRefresh", "FiloStart");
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
        if (!narrow) await CheckPageWidthsAsync();
    }

    private async Task CheckPageWidthsAsync()
    {
        var navigation = Find<DesktopSettingsNavigation>("SettingsNavigation");
        if (window.Width == 1280)
        {
            window.Width = 1600;
            await UntilAsync(() => window.ClientSize.Width >= 1500, "wide settings window");
        }
        foreach (var destination in new[] { "notifications", "remote" })
        {
            await UntilAsync(() => !navigation.IsTransitioning, "previous settings fade finished");
            window.UpdateLayout();
            var outgoing = navigation.Children.OfType<DesktopSettingsPage>().Single();
            double HeadingX() => outgoing.Heading.TranslatePoint(default, window)!.Value.X;
            var left = HeadingX();
            var width = outgoing.Viewport.Bounds.Width;
            Click("SettingsNav" + destination);
            window.UpdateLayout();
            Check(navigation.IsTransitioning && !outgoing.IsHitTestVisible &&
                HeadingX() == left && outgoing.Viewport.Bounds.Width == width,
                $"fade to {destination} keeps outgoing title X {left} -> {HeadingX()} and viewport width {width} -> {outgoing.Viewport.Bounds.Width}");
            var incoming = navigation.Children.OfType<DesktopSettingsPage>().Last();
            var expected = Math.Min(destination == "remote" ? 1000 : 840, window.ClientSize.Width - 432);
            Check(Math.Abs(incoming.Viewport.Bounds.Width - expected) < 1, $"{destination} uses its own content width");
        }
        await UntilAsync(() => !navigation.IsTransitioning, "Remote fade finished");
    }

    private void CheckFiloRows(params string[] names)
    {
        var status = Find<Border>("FiloStatus");
        if (window.Bounds.Width >= 1500)
            Check(Math.Abs(status.Bounds.Width - 952) < 1, "large window uses the wider 1000 unit Remote pane");
        foreach (var name in names)
        {
            var button = Find<Button>(name);
            Check(button.IsHitTestVisible && button.IsEffectivelyEnabled && button.Bounds.Height >= 72 &&
                Math.Abs(status.Bounds.Width - button.Bounds.Width) < 1 &&
                Math.Abs(status.TranslatePoint(default, window)!.Value.X - button.TranslatePoint(default, window)!.Value.X) < 1,
                $"{name} full-width {button.Bounds.Width} x {button.Bounds.Height}");
        }
    }

    internal static void CheckFiloCodes()
    {
        var pairing = new FiloPairing("0.0.0.0", 7435, string.Concat(Enumerable.Repeat("0123456789abcdef", 4)));
        string[] options = ["127.0.0.1", "::1", "192.168.1.42", "192.168.1.42", "fe80::1", "224.0.0.1", "fd11::2", "100.78.1.2"];
        var usable = FiloDeviceCode.Addresses(pairing, options);
        Check(usable.Select(a => a.ToString()).SequenceEqual(["192.168.1.42", "100.78.1.2"]), "eligible addresses in order");
        Check(FiloDeviceCode.Encode(pairing, usable[0], "Workstation") ==
            $"agora-filo-v1.wKgBKg.7435.{pairing.Token}.V29ya3N0YXRpb24", "same wire fixture as the Android decoder");
        Check(FiloDeviceCode.Addresses(new("127.0.0.1", 7435, pairing.Token), options).Length == 0,
            "localhost does not advertise a different interface");
        Check(FiloDeviceCode.Addresses(new("fd11::5", 7435, pairing.Token), options).Single().Equals(IPAddress.Parse("fd11::5")),
            "explicit IPv6 binding wins over LAN candidates");
    }
}
