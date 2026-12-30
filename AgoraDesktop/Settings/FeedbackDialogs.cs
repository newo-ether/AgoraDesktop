using System;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

// Android MainApplicationDialogs: update dialog, pending crash report, one-time follow-up
// messages and the rating prompt. Startup runs them in order: crash, rating prompt, update check.
internal sealed class FeedbackDialogs(IDesktopFeedback feedback, ISettingsSurface surface)
{
    public async Task RunStartupDialogsAsync(string dataRoot)
    {
        if (surface.Closing) return;
        await RunCrashReportAsync(dataRoot);
        if (surface.Closing) return;
        await RunRatingPromptAsync();
        if (surface.Closing) return;
        await CheckDesktopUpdateAtLaunchAsync();
    }

    private async Task CheckDesktopUpdateAtLaunchAsync()
    {
        var info = await feedback.CheckDesktopUpdateIfDueAsync(AppIdentity.VersionName);
        if (info is null || surface.Closing) return;
        await ShowUpdateDialogAsync(info);
    }

    internal async Task ShowUpdateDialogAsync(DesktopUpdateInfo info)
    {
        string titleText = Get("Update available: v%1$s").Replace("%1$s", info.Version);
        var dialog = new MaterialPageDialog(titleText, surface.ReducedMotion);
        dialog.Heading.IsVisible = false;
        var icon = new MaterialIcon { Width = 32, Height = 32, Data = StreamGeometry.Parse(RoundedIcons.Download),
            HorizontalAlignment = HorizontalAlignment.Center };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
        dialog.Section.Children.Add(icon);
        var title = new TextBlock { Text = titleText, FontSize = 23, LineHeight = 29, FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
        dialog.Section.Children.Add(title);
        var notes = new StackPanel();
        var intro = new TextBlock { Text = Get("A new version of Agora is available on GitHub."), FontSize = 14,
            LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        intro.Bind(TextBlock.ForegroundProperty, intro.GetResourceObservable("OnSurface"));
        notes.Children.Add(intro);
        if (!string.IsNullOrWhiteSpace(info.Body))
        {
            notes.Children.Add(new Border { Height = 8 });
            foreach (string raw in info.Body.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("## ", StringComparison.Ordinal))
                {
                    var heading = new TextBlock { Text = line[3..], FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold,
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 2) };
                    heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("OnSurface"));
                    notes.Children.Add(heading);
                }
                else if (line.StartsWith("- ", StringComparison.Ordinal))
                {
                    notes.Children.Add(NoteLine("•  " + line[2..], new Thickness(2, 3, 0, 0)));
                }
                else if (line.Trim().Length == 0) notes.Children.Add(new Border { Height = 4 });
                else notes.Children.Add(NoteLine(line, new Thickness(0, 3, 0, 0)));
            }
        }
        var text = new ScrollViewer { MaxHeight = 300, Margin = new Thickness(0, 16, 0, 0), Content = notes,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.Section.Children.Add(text);
        var later = MaterialControls.DialogAction("Later", "UpdateLater");
        var view = MaterialControls.DialogAction("View Release", "UpdateViewRelease");
        later.Click += (_, _) => dialog.Dismiss();
        view.Click += async (_, _) =>
        {
            var launcher = TopLevel.GetTopLevel(dialog)?.Launcher;
            if (launcher == null || surface.Closing) return;
            dialog.Dismiss("open");
            try { if (!await launcher.LaunchUriAsync(new Uri(info.Url))) surface.Notice(info.Url); }
            catch (Exception error) { surface.Notice(error.Message); }
        };
        dialog.Footer.Children.Add(later);
        dialog.Footer.Children.Add(view);
        dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, later);
    }

    private static TextBlock NoteLine(string text, Thickness margin)
    {
        var line = new TextBlock { Text = text, FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap, Margin = margin };
        line.Bind(TextBlock.ForegroundProperty, line.GetResourceObservable("Muted"));
        return line;
    }

    // Android MainApplicationDialogs pending crash report: opt-in, shown once on the first launch
    // after an unexpected exit; the report leaves the disk only after Submit report is accepted.
    private async Task RunCrashReportAsync(string dataRoot)
    {
        if (surface.DialogOpen) return;
        var reporter = new DesktopCrashReporter(dataRoot);
        string? report = reporter.PendingReport();
        if (report is null || DesktopCrashReporter.SubmissionJson(report, AppIdentity.Name) is not { } payload) return;
        var dialog = new MaterialPageDialog(Get("Agora quit unexpectedly"), surface.ReducedMotion);
        dialog.Heading.IsVisible = false;
        var icon = new MaterialIcon { Width = 40, Height = 40, Data = StreamGeometry.Parse(RoundedIcons.BugReport),
            HorizontalAlignment = HorizontalAlignment.Center };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Error"));
        dialog.Section.Children.Add(icon);
        var title = new TextBlock { Text = Get("Agora quit unexpectedly"), FontSize = 23, LineHeight = 29,
            FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
        dialog.Section.Children.Add(title);
        var message = new TextBlock { Text = Get("Send a report to help fix this crash?"),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
        message.Bind(TextBlock.ForegroundProperty, message.GetResourceObservable("OnSurface"));
        dialog.Section.Children.Add(message);

        var privacyRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var lockIcon = new MaterialIcon { Width = 15, Height = 15, Data = StreamGeometry.Parse(WebUiIcons.Lock),
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        lockIcon.Bind(MaterialIcon.ForegroundProperty, lockIcon.GetResourceObservable("Muted"));
        privacyRow.Children.Add(lockIcon);
        var privacyText = new TextBlock { Text = Get("If you send it, newoether.com receives the crash log, timestamped events, app and OS versions, architecture, CPU model, logical core count and total RAM."),
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 0, 0) };
        privacyText.Bind(TextBlock.ForegroundProperty, privacyText.GetResourceObservable("Muted"));
        Grid.SetColumn(privacyText, 1);
        privacyRow.Children.Add(privacyText);
        var privacy = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10),
            Margin = new Thickness(0, 14, 0, 0), Child = privacyRow };
        privacy.Bind(Border.BackgroundProperty, privacy.GetResourceObservable("BranchSurface"));
        dialog.Section.Children.Add(privacy);

        void AddReportDetails()
        {
            var logRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
            var logLabel = new TextBlock { Text = Get("Report details"), FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Medium,
                LetterSpacing = .1, VerticalAlignment = VerticalAlignment.Center };
            var arrow = new MaterialIcon { Data = StreamGeometry.Parse(RoundedIcons.KeyboardArrowDown), Width = 18, Height = 18 };
            var details = new MaterialButton { Name = "CrashDetails", HorizontalAlignment = HorizontalAlignment.Left,
                Height = 40, CornerRadius = new CornerRadius(20), Padding = new Thickness(12, 0),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { logLabel, arrow } } };
            details.Bind(Button.ForegroundProperty, details.GetResourceObservable("Primary"));
            Avalonia.Automation.AutomationProperties.SetName(details, logLabel.Text);
            logRow.Children.Add(details);
            var copyIcon = new MaterialIcon { Width = 16, Height = 16, Data = StreamGeometry.Parse(RoundedIcons.ContentCopy),
                VerticalAlignment = VerticalAlignment.Center };
            copyIcon.Bind(MaterialIcon.ForegroundProperty, copyIcon.GetResourceObservable("ActionInk"));
            var copy = MaterialControls.IconButton("CrashCopy", Get("Copy"), copyIcon, 32);
            copy.IsVisible = false;
            copy.VerticalAlignment = VerticalAlignment.Center;
            copy.Click += async (_, e) =>
            {
                e.Handled = true;
                if (TopLevel.GetTopLevel(copy)?.Clipboard is not { } clipboard) return;
                try { await clipboard.SetTextAsync(payload); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Clipboard unavailable ({0})", error.GetType().Name); }
            };
            Grid.SetColumn(copy, 1);
            logRow.Children.Add(copy);
            dialog.Section.Children.Add(logRow);

            var traceText = new SelectableTextBlock { Name = "CrashTrace", Text = payload,
                FontFamily = AgoraFontCollection.Code, FontSize = 12,
                LineHeight = 16, TextWrapping = TextWrapping.Wrap };
            traceText.Bind(TextBlock.ForegroundProperty, traceText.GetResourceObservable("Muted"));
            var traceScroll = new ScrollViewer { Padding = new Thickness(12), Content = traceText,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var traceBox = new Border { CornerRadius = new CornerRadius(10), MaxHeight = 200, IsVisible = false,
                Margin = new Thickness(0, 6, 0, 0), Child = traceScroll };
            traceBox.Bind(Border.BackgroundProperty, traceBox.GetResourceObservable("SurfaceHighest"));
            dialog.Section.Children.Add(traceBox);
            details.Click += (_, _) =>
            {
                traceBox.IsVisible = copy.IsVisible = !traceBox.IsVisible;
                arrow.Data = StreamGeometry.Parse(traceBox.IsVisible ? RoundedIcons.KeyboardArrowUp : RoundedIcons.KeyboardArrowDown);
            };
        }

        AddReportDetails();
        var dismiss = MaterialControls.DialogAction("Don't send", "CrashDismiss");
        var submit = MaterialControls.DialogAction("Submit report", "CrashSubmit");
        dismiss.Click += (_, _) => dialog.Dismiss();
        submit.Click += (_, _) => dialog.Dismiss("submit");
        dialog.Footer.Children.Add(dismiss);
        dialog.Footer.Children.Add(submit);
        dialog.Section.Children.Add(dialog.Footer);
        string? result = await surface.ShowAsync(dialog, dismiss);
        if (surface.Closing) return;
        if (result != "submit") { reporter.ClearIfCurrent(report); return; }
        var response = await feedback.SubmitCrashReportAsync(reporter, report, AppIdentity.Name);
        if (response.Accepted) reporter.ClearIfCurrent(report);
        if (surface.Closing) return;
        SubmissionMessage? follow = null;
        if (response.Message is { } received)
            try { if (feedback.ClaimSubmissionMessage(received.Id)) follow = received; }
            catch (Exception) { follow = null; }
        if (follow is not null) await ShowSubmissionMessageAsync(follow);
        else if (response.Accepted) surface.Notice(Get("Crash report sent. Thank you!"));
    }

    internal async Task ShowSubmissionMessageAsync(SubmissionMessage message)
    {
        var dialog = new MaterialPageDialog(message.Title, surface.ReducedMotion);
        var body = new TextBlock { Text = message.Body, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        body.Bind(TextBlock.ForegroundProperty, body.GetResourceObservable("OnSurface"));
        var scroll = new ScrollViewer { MaxHeight = 300, Content = body,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.Section.Children.Add(scroll);
        var ok = MaterialControls.DialogAction(message.ButtonText ?? "OK", "SubmissionMessageOk");
        ok.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(ok);
        dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, ok);
    }

    // Android MainApplicationDialogs rating prompt: only shown on a later launch once enough
    // messages were sent and a week has passed since the first launch.
    private async Task RunRatingPromptAsync()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!feedback.CheckRatingPrompt(now) || surface.DialogOpen) return;
        MaterialPageDialog? dialog = null;
        SubmissionMessage? submitted = null;
        var form = new RatingFormControl(feedback, surface, message =>
        {
            submitted = message;
            dialog?.Dismiss("submitted");
        });
        dialog = new MaterialPageDialog("", surface.ReducedMotion);
        dialog.Heading.IsVisible = false;
        dialog.Section.Margin = new Thickness(24, 20, 24, 20);
        dialog.Section.Children.Add(form);
        dialog.PreferredWidth = 400;
        string? result = await surface.ShowAsync(dialog, null);
        if (surface.Closing) return;
        if (result != "submitted") { feedback.MarkRatingPromptDismissed(); return; }
        feedback.MarkRatingPromptSubmitted();
        if (submitted is not null) await ShowSubmissionMessageAsync(submitted);
    }
}
