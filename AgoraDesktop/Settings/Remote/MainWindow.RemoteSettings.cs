using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution.FiloManagement;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string PairDeviceIcon =
        "M4 3H9Q10 3 10 4V9Q10 10 9 10H4Q3 10 3 9V4Q3 3 4 3Z M5 5V8H8V5Z " +
        "M15 3H20Q21 3 21 4V9Q21 10 20 10H15Q14 10 14 9V4Q14 3 15 3Z M16 5V8H19V5Z " +
        "M4 14H9Q10 14 10 15V20Q10 21 9 21H4Q3 21 3 20V15Q3 14 4 14Z M5 16V19H8V16Z " +
        "M14 14H17V17H14Z M19 14H21V18H19Z M14 19H16V21H14Z M17 18H19V19H21V21H17Z";
    private const string RestartFiloIcon =
        "M12 5V2L7.5 6.5 12 11V7a6 6 0 1 1-5.7 4.1l-1.9-.6A8 8 0 1 0 12 5Z";

    // An accepted transaction belongs to the service manager. The page only owns
    // discovery and presentation, so navigating back never kills the installer.
    internal IFiloManager? RemoteServiceManager { get; set; }
    private CancellationTokenSource? _remoteLifetime;
    private Task<FiloStatus>? _remoteChange;

    private void CloseRemoteSettings()
    {
        _remoteLifetime?.Cancel();
        _remoteLifetime?.Dispose();
        _remoteLifetime = null;
    }

    private void OpenRemoteSettings(Page page)
    {
        CloseRemoteSettings();
        _remoteLifetime = new();
        var cancel = _remoteLifetime.Token;
        var manager = RemoteServiceManager ??= new FiloManager(_runtime);
        var body = page.Body;
        FiloStatus? status = null;
        bool busy = false;
        bool Current() => !cancel.IsCancellationRequested && ReferenceEquals(page, _settingsPage);

        Button CommandRow(string name, string title, string summary, string icon, FiloAction? action = null, bool pair = false)
        {
            var activity = new Border { IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
            var end = new Grid { Width = 24, VerticalAlignment = VerticalAlignment.Center };
            if (pair || action is FiloAction.Install or FiloAction.Configure)
            {
                var arrow = ChatIcon(VoiceIcons.ChevronRight, 22);
                arrow.Bind(WebIcon.ForegroundProperty, arrow.GetResourceObservable("Muted"));
                end.Children.Add(arrow);
                activity.PropertyChanged += (_, e) =>
                {
                    if (e.Property == IsVisibleProperty) arrow.IsVisible = !activity.IsVisible;
                };
            }
            end.Children.Add(activity);
            var row = Page.Row(name, title, summary, icon, () => _ = RunAsync(activity, action, pair), end,
                iconColor: action == FiloAction.Uninstall ? "Error" : "Primary");
            row.MinHeight = 72;
            row.VerticalContentAlignment = VerticalAlignment.Center;
            return row;
        }

        // Keep the Services group and Refresh attached for the lifetime of this page.
        // Detaching a button even briefly loses pointer feedback and keyboard focus.
        var info = new Border();
        var message = new Border { IsVisible = false };
        var installation = new Border { IsVisible = false };
        var services = Page.Group("Services");
        var operations = new List<Button>();

        Button Action(FiloAction action, string icon, string summary = "") =>
            CommandRow("Filo" + action, Get(FiloTitle(action)), summary, icon, action);

        StackPanel StatusGroup()
        {
            var caption = status?.State switch
            {
                null => "Could not read the Filo service.",
                FiloState.NotInstalled => "Not installed",
                FiloState.Running => "Running",
                FiloState.Stopped => "Stopped",
                FiloState.Busy => "Working…",
                _ => "This Filo installation cannot be managed safely."
            };
            string detail = Get(caption);
            if (status is { Installed: true, ShortRevision.Length: > 0 })
                detail += " · " + status.ShortRevision + (status.Modified ? " · " + Get("Local build") : "");
            var statusRow = Page.Information(status == null ? "FiloError" : "FiloStatus", "Filo", detail,
                ShellDeviceIcons.Devices, iconColor: "Primary");
            var rows = new List<Control> { statusRow };
            if (status?.State == FiloState.Running)
                rows.Add(CommandRow("FiloPair", Get("Pair Device"), Get("Scan a QR code or enter the access token manually"),
                    PairDeviceIcon, pair: true));
            if (status is { Managed: true, State: FiloState.Running or FiloState.Stopped })
            {
                var count = status.Clients.Count;
                string title = UiText.Format(count == 1 ? "%1$d Connected Agent" : "%1$d Connected Agents", count);
                rows.Add(CommandRow("FiloConfigure", title, "", ShellDeviceIcons.Apps, FiloAction.Configure));
            }
            return Page.Group(null, rows.ToArray());
        }

        void UpdateServices()
        {
            // Refresh is the only command available in every state, including a failed read.
            while (operations.Count > 1)
            {
                services.Children.Remove(operations[^1]);
                operations.RemoveAt(operations.Count - 1);
            }
            if (status?.State == FiloState.Running)
            {
                operations.Add(Action(FiloAction.Restart, RestartFiloIcon));
                operations.Add(Action(FiloAction.Stop, RoundedIcons.StopCircle));
            }
            else if (status?.State == FiloState.Stopped)
                operations.Add(Action(FiloAction.Start, RoundedIcons.PlayArrow));
            operations[0].CornerRadius = Page.GroupCorners(0, operations.Count);
            for (int i = 1; i < operations.Count; i++)
            {
                operations[i].CornerRadius = Page.GroupCorners(i, operations.Count);
                operations[i].Margin = new Thickness(0, 2, 0, 0);
                services.Children.Add(operations[i]);
            }
        }

        StackPanel? InstallationGroup()
        {
            if (status?.State == FiloState.NotInstalled)
                return Page.Group("Installation",
                    Action(FiloAction.Install, RoundedIcons.Download, Get("Choose which apps to connect to Remote.")));
            if (status?.State is not (FiloState.Running or FiloState.Stopped)) return null;

            var install = new List<Control>();
            if (!status.Modified) install.Add(Action(FiloAction.Upgrade, RoundedIcons.Download));
            if (status.Managed)
                install.Add(Action(FiloAction.Uninstall, RoundedIcons.Delete, Get("Keep settings and paired devices.")));
            return install.Count == 0 ? null : Page.Group("Installation", install.ToArray());
        }

        operations.Add(CommandRow("FiloRefresh", Get("Refresh"), "", RoundedIcons.Refresh));
        services.Children.Add(operations[0]);
        info.Child = new WebCircularProgress(32, 3, ReducedMotion)
        {
            Name = "FiloProgress", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 32)
        };
        body.Children.Add(info);

        void Show(FiloStatus? before, string? notice, bool initial)
        {
            bool stateChanged = initial || before?.State != status?.State;
            bool optionsChanged = stateChanged || before?.Managed != status?.Managed || before?.Modified != status?.Modified;
            if (optionsChanged || before?.ShortRevision != status?.ShortRevision || before?.Clients.Count != status?.Clients.Count)
                info.Child = StatusGroup();
            if (stateChanged) UpdateServices();
            if (optionsChanged)
            {
                installation.Child = InstallationGroup();
                installation.IsVisible = installation.Child != null;
            }
            message.Child = notice == null ? null : Page.Group(null,
                Page.Information("FiloNotice", notice, "", RoundedIcons.Info));
            message.IsVisible = message.Child != null;
            if (initial)
            {
                body.Children.Add(message);
                body.Children.Add(services);
                body.Children.Add(installation);
            }
        }

        async Task RunAsync(Border? activity = null, FiloAction? action = null, bool pair = false)
        {
            if (!Current() || busy || _pageDialog != null) return;
            busy = true;
            bool refreshPage = true;
            string? notice = null;
            var before = status;
            if (activity != null)
            {
                activity.Child = new WebCircularProgress(20, 2, ReducedMotion) { Name = "FiloActionProgress" };
                activity.IsVisible = true;
            }
            try
            {
                if (_remoteChange is { IsCompleted: false } change)
                    await change.WaitAsync(cancel);
                cancel.ThrowIfCancellationRequested();
                if (status != null && pair)
                {
                    var pairing = await manager.PairAsync(status, cancel);
                    if (!Current()) return;
                    activity!.IsVisible = false;
                    await ShowFiloPairingAsync(pairing, cancel);
                    refreshPage = false;
                    return;
                }
                else if (status != null && action.HasValue)
                {
                    var plan = await manager.PrepareAsync(status, action.Value, cancel);
                    if (!Current()) return;
                    if (plan == null) notice = Get("No newer compatible Filo version is available.");
                    else
                    {
                        activity!.IsVisible = false;
                        if (await ConfirmFiloAsync(plan) is { } selected && Current())
                        {
                            activity.IsVisible = true;
                            var pending = _remoteChange = manager.ApplyAsync(plan, selected);
                            status = await pending;
                            return;
                        }
                        refreshPage = false;
                        return;
                    }
                }
                status = await manager.StatusAsync(cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error)
            {
                notice = error switch
                {
                    FiloRateLimitException limit => UiText.Format("GitHub is limiting requests. Try again after %1$s.",
                        limit.RetryAt.ToLocalTime().ToString("G", System.Globalization.CultureInfo.CurrentCulture)),
                    OperationCanceledException => Get("Operation cancelled."),
                    _ => Get("Could not complete the Filo operation. Refresh and try again.")
                };
                status = null;
                if (Current())
                {
                    try { status = await manager.StatusAsync(cancel); }
                    catch (Exception) { /* Keep Refresh available even if status is temporarily unavailable. */ }
                }
            }
            finally
            {
                busy = false;
                if (Current())
                {
                    if (activity != null)
                    {
                        activity.IsVisible = false;
                        activity.Child = null;
                    }
                    if (refreshPage) Show(before, notice, initial: activity == null);
                }
            }
        }
        _ = RunAsync();
    }

    private static string FiloTitle(FiloAction action) => action switch
    {
        FiloAction.Install => "Install Filo",
        FiloAction.Configure => "Connected Agents",
        FiloAction.Upgrade => "Check for Filo updates",
        FiloAction.Start => "Start Filo",
        FiloAction.Stop => "Stop Filo",
        FiloAction.Restart => "Restart Filo",
        FiloAction.Uninstall => "Uninstall Filo",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static string ClientLabel(string id) => id switch
    {
        "agora-desktop" => "Agora Desktop", "codex-desktop" => "Codex Desktop", "codex-cli" => "Codex CLI",
        "claude-code" => "Claude Code", "claude-desktop" => "Claude Desktop", "opencode" => "OpenCode CLI",
        "opencode-desktop" => "OpenCode Desktop", "deepseek-harness" => "DeepSeek Harness",
        "deepseek-service" => "DeepSeek Harness (dsh · LocalSystem)",
        "antigravity-cli" => "Antigravity CLI", "antigravity-desktop" => "Antigravity Desktop",
        _ => id
    };

    private static TextBlock FiloText(string message) => new()
    {
        Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20,
        Margin = new Thickness(0, 0, 0, 8)
    };

    private async Task<string[]?> ConfirmFiloAsync(FiloPlan plan)
    {
        var action = plan.Action;
        var heading = action == FiloAction.Upgrade ? "Update Filo" : FiloTitle(action);
        bool selection = action is FiloAction.Install or FiloAction.Configure;
        var dialog = new FiloSettingsDialog(Get(heading), ReducedMotion, selection ? 720 : 520);
        var accept = MaterialControls.DialogAction(action == FiloAction.Configure ? "Save" : heading, "ApplyFilo");
        var cancel = MaterialControls.DialogAction("Cancel", "CancelFilo");
        var choices = new List<MaterialCheckBox>();
        string note = action switch
        {
            FiloAction.Install => "Only connect apps you want to use from paired devices.",
            FiloAction.Uninstall => "Remove Filo and disconnect Remote? Settings and pairing will be kept.",
            FiloAction.Stop => "Remote will be unavailable until you start Filo again.",
            FiloAction.Start => "Allow paired devices to reconnect to the selected apps?",
            _ => "Remote will reconnect briefly. Your settings and sessions will be kept."
        };
        dialog.Section.Children.Add(FiloText(Get(note)));
        if (action == FiloAction.Upgrade)
            dialog.Section.Children.Add(FiloText(plan.Before.ShortRevision + " → " + plan.Target[..8]));
        if (action == FiloAction.Uninstall)
            accept.Bind(Button.ForegroundProperty, accept.GetResourceObservable("Error"));
        string[] Selection() => !selection ? plan.Before.Clients.ToArray() :
            choices.Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray();
        if (selection)
        {
            void Validate()
            {
                var current = Selection();
                accept.IsEnabled = current.Length != 0 && (action == FiloAction.Install ||
                    !current.ToHashSet(StringComparer.Ordinal).SetEquals(plan.Before.Clients));
            }
            foreach (var id in plan.Available)
            {
                var check = new MaterialCheckBox(reduced: ReducedMotion)
                {
                    Name = "FiloClient" + choices.Count, Tag = id, Content = ClientLabel(id),
                    IsChecked = plan.Before.Clients.Contains(id) || plan.Before.Clients.Count == 0 && id == "agora-desktop",
                    HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 50,
                    Padding = new Thickness(14, 10), FontSize = 15
                };
                choices.Add(check);
                check.IsCheckedChanged += (_, _) => Validate();
            }
            if (choices.Count == 0) dialog.Section.Children.Add(FiloText(Get("No supported apps were found.")));
            else dialog.Section.Children.Add(FiloClientChoices(choices));
            Validate();
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => { if (accept.IsEnabled) dialog.Dismiss("apply"); };
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        return await OpenPageDialogAsync(dialog, cancel) == "apply" ? Selection() : null;
    }

    private static Control FiloClientChoices(List<MaterialCheckBox> choices)
    {
        var desktop = new StackPanel();
        var cli = new StackPanel();
        var services = new StackPanel();
        foreach (var choice in choices)
        {
            (choice.Tag switch
            {
                "deepseek-service" => services,
                "codex-cli" or "claude-code" or "opencode" or "antigravity-cli" => cli,
                _ => desktop
            }).Children.Add(choice);
        }

        var layout = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto,Auto"), ColumnSpacing = 12 };
        void Add(StackPanel group, string title, int row)
        {
            if (group.Children.Count == 0) return;
            var label = FiloText(Get(title));
            label.FontWeight = FontWeight.Medium;
            label.Margin = new Thickness(14, 12, 0, 4);
            label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("Primary"));
            group.Children.Insert(0, label);
            Grid.SetColumnSpan(group, 2);
            Grid.SetRow(group, row);
            layout.Children.Add(group);
        }
        Add(desktop, "Desktop Apps", 0);
        Add(cli, "Command Line", 1);
        Add(services, "Services", 2);
        layout.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 592 && desktop.Children.Count > 0 && cli.Children.Count > 0;
            Grid.SetColumnSpan(desktop, wide ? 1 : 2);
            Grid.SetColumnSpan(cli, wide ? 1 : 2);
            Grid.SetColumn(cli, wide ? 1 : 0);
            Grid.SetRow(cli, wide ? 0 : 1);
        };
        return layout;
    }
}
