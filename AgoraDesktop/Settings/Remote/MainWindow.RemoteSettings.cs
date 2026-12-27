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
        bool Current() => !cancel.IsCancellationRequested && ReferenceEquals(page, _settingsPage);

        Button CommandRow(string name, string title, string summary, string icon, FiloAction? action = null, bool pair = false)
        {
            var activity = new Border { IsVisible = false };
            return Page.Row(name, title, summary, icon, () => _ = RunAsync(activity, action, pair), activity);
        }

        void Show(string? notice = null)
        {
            body.Children.Clear();
            var rows = new List<Control>();
            if (status == null)
            {
                rows.Add(Page.Information("FiloError", "Filo", Get("Could not read the Filo service."), RoundedIcons.Info));
            }
            else
            {
                var caption = status.State switch
                {
                    FiloState.NotInstalled => "Not installed",
                    FiloState.Running => "Running",
                    FiloState.Stopped => "Stopped",
                    FiloState.Busy => "Working…",
                    _ => "This Filo installation cannot be managed safely."
                };
                string detail = Get(caption);
                if (status.ShortRevision.Length > 0 && status.Installed)
                    detail += " · " + status.ShortRevision + (status.Modified ? " · " + Get("Local build") : "");
                rows.Add(Page.Information("FiloStatus", "Filo", detail, RoundedIcons.Cloud));
            }
            rows.Add(CommandRow("FiloRefresh", Get("Refresh"), "", RoundedIcons.Refresh));
            body.Children.Add(Page.Group(null, rows.ToArray()));
            if (notice != null) body.Children.Add(Page.Group(null,
                Page.Information("FiloNotice", notice, "", RoundedIcons.Info)));

            Control Action(FiloAction action, string icon, string summary = "") =>
                CommandRow("Filo" + action, Get(FiloTitle(action)), summary, icon, action);
            if (status?.State == FiloState.NotInstalled)
            {
                body.Children.Add(Page.Group("Installation",
                    Action(FiloAction.Install, RoundedIcons.Download, Get("Choose which apps to connect to Remote."))));
                return;
            }
            if (status?.State is not (FiloState.Running or FiloState.Stopped)) return;
            var operations = new List<Control>();
            if (status.Managed)
                operations.Add(Action(FiloAction.Configure, RoundedIcons.Extension,
                    string.Join(" · ", status.Clients.Select(ClientLabel))));
            if (status.State == FiloState.Running)
            {
                operations.Add(CommandRow("FiloPair", Get("Pair a device"), Get("Show the address and access token."),
                    RoundedIcons.Link, pair: true));
                operations.Add(Action(FiloAction.Restart, RoundedIcons.Refresh));
                operations.Add(Action(FiloAction.Stop, RoundedIcons.StopCircle));
            }
            else operations.Add(Action(FiloAction.Start, RoundedIcons.PlayArrow));
            body.Children.Add(Page.Group("Services", operations.ToArray()));

            var install = new List<Control>();
            if (!status.Modified) install.Add(Action(FiloAction.Upgrade, RoundedIcons.Download));
            if (status.Managed)
                install.Add(Action(FiloAction.Uninstall, RoundedIcons.Delete, Get("Keep settings and paired devices.")));
            if (install.Count != 0) body.Children.Add(Page.Group("Installation", install.ToArray()));
        }

        async Task RunAsync(Border? activity = null, FiloAction? action = null, bool pair = false)
        {
            if (!Current() || !body.IsEnabled || _pageDialog != null) return;
            body.IsEnabled = false;
            string? notice = null;
            // Only initial discovery has no rows. Keep the page behind a confirmation stable.
            if (activity == null)
                body.Children.Add(new WebCircularProgress(32, 3, ReducedMotion)
                {
                    Name = "FiloProgress", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 32)
                });
            else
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
                if (Current())
                {
                    body.IsEnabled = true;
                    Show(notice);
                }
            }
        }
        _ = RunAsync();
    }

    private static string FiloTitle(FiloAction action) => action switch
    {
        FiloAction.Install => "Install Filo",
        FiloAction.Configure => "Connected apps",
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
        "opencode-admin" => "OpenCode CLI (Admin)",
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
        var dialog = new WebPageDialog(Get(heading), ReducedMotion);
        var accept = MaterialControls.DialogAction(action == FiloAction.Configure ? "Save" : heading, "ApplyFilo");
        var cancel = MaterialControls.DialogAction("Cancel", "CancelFilo");
        var choices = new List<MaterialCheckBox>();
        bool selection = action is FiloAction.Install or FiloAction.Configure;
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
                    !current.SequenceEqual(plan.Before.Clients));
            }
            foreach (var id in plan.Available)
            {
                var check = new MaterialCheckBox
                {
                    Name = "FiloClient" + choices.Count, Tag = id, Content = ClientLabel(id),
                    IsChecked = plan.Before.Clients.Contains(id) || plan.Before.Clients.Count == 0 && id == "agora-desktop",
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                choices.Add(check);
                check.IsCheckedChanged += (_, _) => Validate();
                dialog.Section.Children.Add(check);
            }
            if (choices.Count == 0) dialog.Section.Children.Add(FiloText(Get("No supported apps were found.")));
            Validate();
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => { if (accept.IsEnabled) dialog.Dismiss("apply"); };
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, cancel) == "apply" ? Selection() : null;
    }

    private async Task ShowFiloPairingAsync(FiloPairing pairing, CancellationToken cancel)
    {
        var dialog = new WebPageDialog(Get("Pair a device"), ReducedMotion);
        string address = pairing.Address switch
        {
            "0.0.0.0" or "::" => FirstLanAddress() is { Length: > 0 } ip ? ip : Get("This computer’s IP address"),
            _ => pairing.Address
        };
        dialog.Section.Children.Add(FiloText(address + " · " + UiText.Detail(Get("Port"), pairing.Port)));
        dialog.Section.Children.Add(FiloText(Get("Enter this token only on your own device. It will hide in one minute.")));
        var key = new SelectableTextBlock
        {
            Name = "FiloToken", Text = pairing.Token, TextWrapping = TextWrapping.Wrap,
            FontFamily = FontFamily.Default, FontSize = 16, LineHeight = 24
        };
        dialog.Section.Children.Add(key);
        var close = MaterialControls.DialogAction("Close", "CloseFiloPairing");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close);
        dialog.Section.Children.Add(dialog.Footer);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var modal = OpenPageDialogAsync(dialog, close);
        if (await Task.WhenAny(modal, Task.Delay(TimeSpan.FromMinutes(1), timer.Token)) != modal)
            dialog.Dismiss();
        timer.Cancel();
        key.Text = "";
        await modal;
    }
}
