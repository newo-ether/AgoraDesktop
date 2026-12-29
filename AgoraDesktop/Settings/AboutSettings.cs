using System;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class AboutSettings(IDesktopFeedback feedback, DesktopSettingsStore preferences,
    ISettingsSurface surface, Page page)
{
    public void Render()
    {
        var dialogs = new FeedbackDialogs(feedback, surface);
        var documentation = new SettingsDocumentation(preferences, surface);
        const string project = "https://github.com/newo-ether/AgoraDesktop";
        string version = AppIdentity.VersionName;
        Button Link(string id, string title, string text, string glyph, string url) =>
            Page.Row("About" + id, Get(title), text, glyph, async () =>
            {
                if (!surface.IsCurrent(page) || TopLevel.GetTopLevel(page)?.Launcher is not { } launcher) return;
                try { if (!await launcher.LaunchUriAsync(new Uri(url)) && surface.IsCurrent(page)) surface.Notice(url); }
                catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
            }, id == "Licenses" ? null : SettingsControls.Glyph(RoundedIcons.OpenInNew, 18),
                iconColor: "Muted", headlinePadding: text.Length == 0 ? 6 : 0);
        page.Body.Children.Add(Page.Group(Get("Info"),
            Page.Information("AboutDeveloper", Get("Developer"), Get("Newo Ether · Solo developer"), RoundedIcons.Person),
            Page.Information("AboutVersion", Get("Version"), "Agora Desktop " + version, RoundedIcons.Info)));
        var auto = Page.Switch("AboutAutoCheck", "Auto-Check for Updates", "Check on app launch (at most once per day)",
            SettingsSymbols.Sync, () => feedback.DesktopAutoUpdate, () =>
            {
                if (!surface.IsCurrent(page)) return;
                try
                {
                    var next = !feedback.DesktopAutoUpdate;
                    preferences.Update(root => root["desktopAutoUpdateCheck"] = next);
                }
                catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
            });
        auto.MinHeight = 80;
        var download = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(RoundedIcons.Download),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        download.Bind(WebIcon.ForegroundProperty, download.GetResourceObservable("Primary"));
        var spinner = new WebCircularProgress(24, 2.5, surface.ReducedMotion)
        { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        spinner.Bind(WebCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
        var updateIcon = new WebCrossfade(download);
        var updateLabel = new WebCrossfadeText(Get("Check for Updates"), 16, 20, FontWeight.Medium, "AboutUpdateLabel",
            letterSpacing: .5, durationMs: 250);
        bool checking = false;
        string? updateStatus = null;
        string UpdateText() => checking ? Get("Checking...") : updateStatus ?? Get("Check for Updates");
        var updates = Page.Row("AboutReleases", Get("Check for Updates"), updateIcon, updateLabel,
            Get("Check GitHub for the latest release"), async () =>
            {
                if (checking || !surface.IsCurrent(page)) return;
                checking = true; updateIcon.Update(spinner, !surface.ReducedMotion); updateLabel.Update(UpdateText(), !surface.ReducedMotion);
                DesktopUpdateInfo? info = null;
                try
                {
                    info = await feedback.CheckDesktopUpdateAsync(AppIdentity.VersionName);
                    if (info is null)
                        updateStatus = Get("You're up to date (v%1$s)").Replace("%1$s", AppIdentity.VersionName);
                }
                catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
                checking = false;
                if (!surface.IsCurrent(page)) return;
                updateIcon.Update(download, !surface.ReducedMotion); updateLabel.Update(UpdateText(), !surface.ReducedMotion);
                if (info is not null) await dialogs.ShowUpdateDialogAsync(info);
            });
        page.Body.Children.Add(Page.Group("Updates", updates, auto));
        var docs = Page.Switch("SettingsDocumentation", "Show Documentation Links",
            "Display documentation button on settings pages", RoundedIcons.MenuBook, documentation.Enabled, () =>
            {
                if (!surface.IsCurrent(page)) return;
                bool next = !documentation.Enabled();
                try { preferences.Update(root => root["showDocumentationFab"] = next); }
                catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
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
        // Android SettingsAboutPage: the rating title and its card form one unit below the link groups.
        var rateLabel = new TextBlock { Text = Get("Rate"), FontSize = 14, LineHeight = 20, LetterSpacing = .1,
            FontWeight = FontWeight.Medium, Margin = new Thickness(16, 12, 16, 12) };
        rateLabel.Bind(TextBlock.ForegroundProperty, rateLabel.GetResourceObservable("Primary"));
        var ratingCard = new Border { Name = "AboutRatingCard", CornerRadius = new CornerRadius(28),
            Padding = new Thickness(20),
            Child = new RatingFormControl(feedback, surface, message =>
            {
                if (message is not null && surface.IsCurrent(page)) _ = dialogs.ShowSubmissionMessageAsync(message);
            }) };
        ratingCard.Bind(Border.BackgroundProperty, ratingCard.GetResourceObservable("Tonal1"));
        page.Body.Children.Add(new StackPanel { Name = "AboutRating", Children = { rateLabel, ratingCard } });
    }
}
