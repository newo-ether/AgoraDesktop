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
        ToolTip.SetTip(SettingsButton, Get("Settings"));
        AutomationProperties.SetName(NewChatButton, Get("New Chat"));
        ToolTip.SetTip(NewChatButton, Get("New Chat"));
        SearchEmpty.Text = Get("No conversations");
        DraftInput.PlaceholderText = Get("Ask Agora anything...");
        ConversationSearch.PlaceholderText = Get("Search");
        AutomationProperties.SetName(LoopStop, Get("Stop loop"));
        ToolTip.SetTip(LoopStop, Get("Stop loop"));
    }

    private void RenderLanguageSettings(Page page)
    {
        var rows = new List<Control>();
        foreach (var (code, name) in Languages)
        {
            string title = code == "system" ? Get(name) : name;
            var radio = new RadioButton
            {
                Name = "LanguageChoice_" + code, IsChecked = Selection == code,
                Classes = { "interactionChoice" }, HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 72, Padding = new Thickness(28, 12, 16, 12),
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
            }, SettingsControls.Glyph(RoundedIcons.OpenInNew, 20));
        page.Body.Children.Add(Page.Group(Get("Info"),
            Page.Row("AboutDeveloper", Get("Developer"), Get("Newo Ether · Solo developer"), RoundedIcons.Person, () => { }),
            Page.Row("AboutVersion", Get("Version"), "Agora Desktop " + version, RoundedIcons.Info, () => { })));
        page.Body.Children.Add(Page.Group(Get("Updates"),
            Link("Releases", "Check for Updates", Get("Check GitHub for the latest release"), RoundedIcons.Download, project + "/releases")));
        page.Body.Children.Add(Page.Group(Get("Links"),
            Link("Website", "Website", "agora.newoether.com", RoundedIcons.Language, "https://agora.newoether.com"),
            Link("GitHub", "GitHub", "newo-ether/AgoraDesktop", RoundedIcons.Code, project),
            Link("Issues", "Issue Tracker", "", RoundedIcons.BugReport, project + "/issues"),
            Link("Contribute", "Contribute", "", RoundedIcons.VolunteerActivism, project + "/pulls"),
            Link("Privacy", "Privacy Policy", "Agora", RoundedIcons.VerifiedUser, "https://github.com/newo-ether/Agora/blob/master/PRIVACY.md"),
            Link("Licenses", "License", "Third-party notices", RoundedIcons.Policy, project + "/blob/master/NOTICE.md")));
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
                RoundedIcons.QuestionAnswer, Enabled, () =>
                {
                    bool enable = !Enabled();
                    try { _runtime.Settings.Update(root => root["askUserEnabled"] = enable); RefreshContextUsage(); }
                    catch (Exception error) { Notice(error.Message); }
                    page.Body.Children.Clear(); RenderInteractionSettings(page);
                })
        };
        if (Enabled())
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
        page.Body.Children.Add(Page.Group(Get("Interaction"), rows.ToArray()));
    }
}
