using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void ApplyLanguage()
    {
        UpdateWelcomeLanguage();
        DrawerTasksLabel.Text = Get("Tasks");
        DrawerNewChatLabel.Text = Get("New Chat");
        DrawerSettingsLabel.Text = Get("Settings");
        AutomationProperties.SetName(SettingsButton, Get("Settings"));
        AutomationProperties.SetName(NewChatButton, Get("New Chat"));
        SearchEmpty.Text = Get("No conversations");
        DraftInput.PlaceholderText = Get("Ask Agora anything...");
        ConversationSearch.PlaceholderText = Get("Search");
        AutomationProperties.SetName(LoopStop, Get("Stop loop"));
    }

    private void RenderLanguageSettings(Page page)
    {
        var rows = new List<Control>();
        for (int row = 0; row < Languages.Length; row++)
        {
            var (code, name) = Languages[row];
            string title = code == "system" ? Get(name) : name;
            var radio = new MaterialRadioButton
            {
                Name = "LanguageChoice_" + code, IsChecked = Selection == code,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 72, Padding = new Thickness(28, 12, 16, 12),
                CornerRadius = Page.GroupCorners(row, Languages.Length),
                Content = new TextBlock { Text = title, FontSize = 16, FontWeight = Selection == code ? FontWeight.Bold : FontWeight.Normal },
                GroupName = "AppLanguage"
            };
            AutomationProperties.SetName(radio, title);
            var card = new Border { Child = radio, ClipToBounds = true };
            card.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
            radio.Click += (_, _) =>
            {
                if (Selection == code || _settingsShell is null) return;
                try { _runtime.Settings.Update(root => root["appLanguage"] = code); }
                catch (Exception error) { Notice(error.Message); page.Body.Children.Clear(); RenderLanguageSettings(page); return; }
                var offset = page.Viewport.Offset;
                var previousFocus = _settingsFocusReturn;
                UiText.Initialize(_runtime);
                ApplyLanguage();
                UpdateChatTitle();
                UpdateLoopCountdown();
                RefreshChatModel(_presentedModel);
                _settingsNavigation?.Cancel();
                Shell.Children.Remove(_settingsShell);
                _settingsNavigation = null; _settingsShell = null; _settingsPage = null; _settingsDestination = "";
                OpenSection(false, "language");
                _settingsFocusReturn = previousFocus;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_settingsDestination != "language" || _settingsPage is not { } current) return;
                    current.Viewport.Offset = offset;
                    current.GetVisualDescendants().OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)?.Focus();
                }, DispatcherPriority.Loaded);
            };
            rows.Add(card);
        }
        page.Body.Children.Add(Page.Group(Get("Language"), rows.ToArray()));
    }

    private async System.Threading.Tasks.Task CheckReleaseAsync(bool automatic)
    {
        try
        {
            var latest = await _runtime.CheckDesktopReleaseAsync(automatic);
            if (_windowClosed) return;
            if (latest is null)
            {
                if (!automatic) Notice(Get("No published release found."));
                return;
            }
            if (latest <= typeof(MainWindow).Assembly.GetName().Version)
            {
                if (!automatic) Notice(Get("You're up to date."));
                return;
            }
            if (await ConfirmDestructiveActionAsync(Get("Update available: v%1$s").Replace("%1$s", latest.ToString()),
                "newo-ether/AgoraDesktop", "Open", "Cancel"))
                await Launcher.LaunchUriAsync(new Uri("https://github.com/newo-ether/AgoraDesktop/releases/latest"));
        }
        catch (Exception error) { if (!automatic && !_windowClosed) Notice(error.Message); }
    }

    private void RenderAboutSettings(Page page)
    {
        const string project = "https://github.com/newo-ether/AgoraDesktop";
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString() ?? "—";
        Button Link(string id, string title, string text, string glyph, string url) =>
            Page.Row("About" + id, Get(title), text, glyph, async () =>
            {
                try { if (!await Launcher.LaunchUriAsync(new Uri(url))) Notice(url); }
                catch (Exception error) { Notice(error.Message); }
            }, id == "Licenses" ? null : SettingsControls.Glyph(RoundedIcons.OpenInNew, 18),
                iconColor: "Muted", headlinePadding: text.Length == 0 ? 6 : 0);
        page.Body.Children.Add(Page.Group(Get("Info"),
            Page.Information("AboutDeveloper", Get("Developer"), Get("Newo Ether · Solo developer"), RoundedIcons.Person),
            Page.Information("AboutVersion", Get("Version"), "Agora Desktop " + version, RoundedIcons.Info)));
        var auto = Page.Switch("AboutAutoCheck", "Auto-Check for Updates", "Check on app launch (at most once per day)",
            SettingsSymbols.Sync, () => _runtime.DesktopAutoUpdate, () =>
            {
                try
                {
                    var next = !_runtime.DesktopAutoUpdate;
                    _runtime.Settings.Update(root => root["desktopAutoUpdateCheck"] = next);
                }
                catch (Exception error) { Notice(error.Message); }
            });
        auto.MinHeight = 80;
        page.Body.Children.Add(Page.Group("Updates",
            Page.Row("AboutReleases", Get("Check for Updates"), Get("Check GitHub for the latest release"),
                RoundedIcons.Download, async () => await CheckReleaseAsync(false)), auto));
        var docs = Page.Switch("SettingsDocumentation", "Show Documentation Links",
            "Display documentation button on settings pages", RoundedIcons.MenuBook, ShowDocumentation, () =>
            {
                bool next = !ShowDocumentation();
                try { _runtime.Settings.Update(root => root["showDocumentationFab"] = next); }
                catch (Exception error) { Notice(error.Message); }
            });
        docs.MinHeight = 80;
        page.Body.Children.Add(Page.Group("Documentation", docs));
        page.Body.Children.Add(Page.Group(Get("Links"),
            Link("Website", "Website", "agora.newoether.com", RoundedIcons.Language, "https://agora.newoether.com"),
            Link("GitHub", "GitHub", "", RoundedIcons.Code, project),
            Page.Information("AboutSponsor", Get("Sponsor"), Get("GitHub Sponsors is not available yet."), SettingsSymbols.FavoriteBorder),
            Link("Issues", "Issue Tracker", "", RoundedIcons.BugReport, project + "/issues"),
            Link("Contribute", "Contribute", "", RoundedIcons.VolunteerActivism, project + "/pulls"),
            Link("Privacy", "Privacy Policy", "", RoundedIcons.VerifiedUser, "https://github.com/newo-ether/Agora/blob/master/PRIVACY.md"),
            Link("Licenses", "License", "GNU GPLv3", RoundedIcons.Policy, project + "/blob/master/LICENSE")));
    }

    private bool ShowDocumentation() =>
        !_runtime.Settings.Read().Element.TryGetProperty("showDocumentationFab", out var field) ||
        field.ValueKind != System.Text.Json.JsonValueKind.False;

    private void AddDocumentation(Page page, string? path)
    {
        if (path is null || !ShowDocumentation()) return;
        var button = new MaterialActionFab(RoundedIcons.MenuBook, () => ReducedMotion) { Name = "SettingsDocumentationFab" };
        button.SetLabel(Get("Documentation"), false);
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            var uri = new Uri($"https://newo-ether.github.io/Agora/{UiText.DocumentationPrefix}{path}/");
            try { if (!await Launcher.LaunchUriAsync(uri)) Notice(uri.ToString()); }
            catch (Exception error) { Notice(error.Message); }
        };
        page.Children.Add(new Border
        {
            Child = button, Height = 56, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 16)
        });
        var pad = page.Body.Margin;
        page.Body.Margin = new Thickness(pad.Left, pad.Top, pad.Right, pad.Bottom + 80);
    }

    private void RenderInteractionSettings(Page page)
    {
        bool Enabled()
        {
            var root = _runtime.Settings.Read().Element;
            return !root.TryGetProperty("askUserEnabled", out var enabled) || enabled.ValueKind != System.Text.Json.JsonValueKind.False;
        }

        var rows = new List<Control>
        {
            Page.Switch("SettingsAskUser", Get("Let the assistant ask me"), Get("Gives the model a tool to ask you a question and wait for your choice"),
                InteractionHelpPath, Enabled, () =>
                {
                    bool enable = !Enabled();
                    try { _runtime.Settings.Update(root => root["askUserEnabled"] = enable); RefreshContextUsage(); }
                    catch (Exception error) { Notice(error.Message); }
                })
        };
        {
            var presets = DesktopRuntime.QuestionTimeouts;
            rows.Add(new DesktopSettingsSlider("SettingsQuestionTimeout", Get("Timeout"),
                Get("How long to wait for a blocking question set. Unanswered questions are skipped when time runs out."),
                RoundedIcons.Timer, 0, presets.Count - 1, presets.ToList().IndexOf(_runtime.QuestionTimeoutMinutes), true, ReducedMotion,
                index => Get("%1$d min").Replace("%1$d", presets[(int)Math.Round(index)].ToString()), index =>
                {
                    try { _runtime.Settings.Update(root => root["askUserTimeoutMinutes"] = presets[(int)Math.Round(index)]); }
                    catch (Exception error) { Notice(error.Message); page.Body.Children.Clear(); RenderInteractionSettings(page); }
                }));
        }
        rows[0].MinHeight = 80;
        page.Body.Children.Add(Page.Group(Get("Interaction"), rows.ToArray()));
    }
}
