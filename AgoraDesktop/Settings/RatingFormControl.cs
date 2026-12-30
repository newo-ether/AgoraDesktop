using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

// Android ui/settings/RatingForm.kt. The form owns its submit state; callers only receive the
// follow-up message (already claimed for this installation) once a rating was accepted.
internal sealed class RatingFormControl : StackPanel
{
    private const int CommentLimit = 10_000;
    private const string ProjectUrl = "https://github.com/newo-ether/AgoraDesktop";
    private readonly IRatingService runtime;
    private readonly ISettingsSurface surface;
    private readonly Func<bool> reduced;
    private readonly Action<SubmissionMessage?>? onSubmitted;
    private readonly StarButton[] stars = new StarButton[5];
    private readonly TextBox nameField;
    private readonly TextBox emailField;
    private readonly TextBox commentField;
    private readonly TextBlock commentCount;
    private readonly Border errorBlock;
    private bool? countFull;
    private readonly MaterialButton submit;
    private readonly ContentCrossfade submitContent;
    private readonly MaterialCircularProgress spinner;
    private readonly TextBlock submitLabel;
    private readonly TextBlock successLabel;
    private Color background;
    private Color foreground;
    private FrameTimer? colorClock;
    private int rating;
    private bool submitting;
    private bool submitted;
    private bool failed;
    private bool attached;

    public RatingFormControl(IRatingService runtime, ISettingsSurface surface, Action<SubmissionMessage?>? onSubmitted = null)
    {
        this.runtime = runtime;
        this.surface = surface;
        reduced = () => surface.ReducedMotion;
        this.onSubmitted = onSubmitted;
        Name = "RatingForm";

        Children.Add(new TextBlock { Name = "RatingTitle", Text = Get("Rate Agora"), FontSize = 28, LineHeight = 35,
            FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        var description = Muted(new TextBlock { Name = "RatingDescription",
            Text = Get("This project was developed by a single person. I truly appreciate your feedback."),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 20) });
        Children.Add(description);

        // Keep upstream identity independent of the application name used to build a derivative.
        bool modifiedPackage = AppIdentity.Name != "AgoraDesktop";
        if (modifiedPackage)
        {
            var modified = new StackPanel();
            modified.Children.Add(Muted(new TextBlock { Name = "RatingModifiedTitle", Text = Get("Modified Version"),
                FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap }));
            modified.Children.Add(Muted(new TextBlock { Name = "RatingModifiedBody", Margin = new Thickness(0, 6, 0, 0),
                Text = Get("This app uses a different package name from the original project and has been repackaged or modified. The original project is Agora, developed by newo-ether. Changes in this version are the responsibility of its distributor and do not represent the original author."),
                FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap }));
            var block = new Border { Name = "RatingModifiedBlock", CornerRadius = new CornerRadius(16), Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 12), Child = modified };
            block.Bind(Border.BackgroundProperty, block.GetResourceObservable("SurfaceHigh"));
            Children.Add(block);
        }
        Children.Add(Muted(new TextBlock { Name = "RatingCredit", Text = Get("Agora · Developed by newo-ether"),
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap }));

        // Compose's Row constrains the label so long project names wrap; a horizontal StackPanel
        // measures its children unbounded and clipped the text at the dialog edge.
        var projectRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var projectIcon = new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.OpenInNew),
            VerticalAlignment = VerticalAlignment.Center };
        projectIcon.Bind(MaterialIcon.ForegroundProperty, projectIcon.GetResourceObservable("Primary"));
        projectRow.Children.Add(projectIcon);
        var projectLabel = new TextBlock { Name = "RatingProjectLabel", VerticalAlignment = VerticalAlignment.Center,
            Text = modifiedPackage ? Get("View Original Project") : Get("Original project: github.com/newo-ether/AgoraDesktop"),
            FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Medium, LetterSpacing = .1,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        Grid.SetColumn(projectLabel, 1);
        projectRow.Children.Add(projectLabel);
        var project = new MaterialButton { Name = "RatingProjectLink", Classes = { "textAction" }, Content = projectRow,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            MinHeight = 40, Padding = new Thickness(12, 0), Margin = new Thickness(0, 0, 0, 12) };
        project.Click += async (_, _) =>
        {
            try
            {
                var launcher = TopLevel.GetTopLevel(this)?.Launcher;
                if (launcher is null || !await launcher.LaunchUriAsync(new Uri(ProjectUrl))) Notify(ProjectUrl);
            }
            catch (Exception error) { Notify(error.Message); }
        };
        Children.Add(project);

        var starRow = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 20) };
        for (int i = 1; i <= 5; i++)
        {
            var star = new StarButton(i, reduced);
            star.Click += (_, e) =>
            {
                e.Handled = true;
                rating = rating == star.Index ? 0 : star.Index;
                RefreshStars();
                RefreshState(true);
            };
            stars[i - 1] = star;
            starRow.Children.Add(star);
            if (i < 5) starRow.Children.Add(new Border { Width = 2 });
        }
        Children.Add(starRow);

        nameField = FieldInput("RatingName", singleLine: true);
        Children.Add(new MaterialOutlinedField(Get("Your Name (optional)"), nameField, floating: true) { Margin = new Thickness(0, 8, 0, 2) });
        emailField = FieldInput("RatingEmail", singleLine: true);
        Children.Add(new MaterialOutlinedField(Get("Your Email (optional)"), emailField, floating: true) { Margin = new Thickness(0, 8, 0, 2) });
        commentField = FieldInput("RatingComment", singleLine: false);
        commentField.TextChanged += (_, _) =>
        {
            string text = commentField.Text ?? "";
            if (text.Length > CommentLimit)
            {
                int caret = commentField.CaretIndex;
                commentField.Text = text[..CommentLimit];
                commentField.CaretIndex = Math.Min(caret, CommentLimit);
                text = commentField.Text ?? "";
            }
            PaintCount(text.Length);
        };
        Children.Add(new MaterialOutlinedField(Get("Comment (optional)"), commentField, floating: true, labelTop: true) { Margin = new Thickness(0, 8, 0, 0) });
        commentCount = new TextBlock { Name = "RatingCommentCount", FontSize = 11, LineHeight = 16,
            HorizontalAlignment = HorizontalAlignment.Stretch, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 2, 0, 12) };
        Children.Add(commentCount);
        PaintCount(0);

        var privacy = new TextBlock { Name = "RatingPrivacy",
            Text = Get("Your rating will be uploaded anonymously to newoether.com. Only the fields you fill in are transmitted. No other data is collected."),
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 16) };
        privacy.Bind(TextBlock.ForegroundProperty, privacy.GetResourceObservable("ActionInk"));
        Children.Add(privacy);

        var errorText = Muted(new TextBlock { Name = "RatingErrorText", Text = Get("Failed to submit. Please try again."),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(12) });
        errorBlock = new Border { Name = "RatingErrorBlock", CornerRadius = new CornerRadius(16), IsVisible = false,
            Margin = new Thickness(0, 0, 0, 12), Child = errorText };
        errorBlock.Bind(Border.BackgroundProperty, errorBlock.GetResourceObservable("SurfaceHigh"));
        Children.Add(errorBlock);

        spinner = new MaterialCircularProgress(22, 2.5, reduced());
        submitLabel = new TextBlock { Name = "RatingSubmitLabel", Text = Get("Submit"), FontSize = 14, LineHeight = 20,
            FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        successLabel = new TextBlock { Name = "RatingSuccessLabel", Text = Get("Thanks for your feedback!"), FontSize = 14,
            LineHeight = 20, FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        submitContent = new ContentCrossfade(submitLabel);
        // AnimateColors already interpolates each frame. A second brush transition
        // from the common Button style would restart on every frame.
        submit = new MaterialButton { Name = "RatingSubmit", Transitions = null, Height = 52, MinHeight = 52, CornerRadius = new CornerRadius(26),
            Padding = new Thickness(20, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = submitContent };
        submit.Click += (_, _) => { if (IsReady) _ = SubmitAsync(); };
        Children.Add(submit);

        attached = false;
        Snapshot();
        AttachedToVisualTree += (_, _) => { attached = true; Snapshot(); };
        DetachedFromVisualTree += (_, _) => { attached = false; colorClock?.Stop(); };
        ActualThemeVariantChanged += (_, _) => { if (attached && colorClock?.IsEnabled != true) Snapshot(); };
    }

    private bool IsReady => rating > 0 && !submitting && !submitted;

    private TextBox FieldInput(string name, bool singleLine) => new MaterialTextField
    {
        Name = name, FontSize = 16, Padding = new Thickness(15, singleLine ? 0 : 12),
        AcceptsReturn = !singleLine,
        TextWrapping = singleLine ? TextWrapping.NoWrap : TextWrapping.Wrap,
        MinHeight = singleLine ? 56 : 104, MaxHeight = singleLine ? 56 : 152,
        VerticalContentAlignment = singleLine ? VerticalAlignment.Center : VerticalAlignment.Top
    };

    private static TextBlock Muted(TextBlock text)
    {
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("Muted"));
        return text;
    }

    private void Notify(string text)
    {
        if (attached && !surface.Closing) surface.Notice(text);
    }

    private void PaintCount(int length)
    {
        commentCount.Text = $"{length}/{CommentLimit}";
        bool full = length >= CommentLimit;
        if (countFull == full) return;
        countFull = full;
        commentCount.Bind(TextBlock.ForegroundProperty, commentCount.GetResourceObservable(full ? "Error" : "DisclosureInk"));
    }

    private void RefreshStars()
    {
        for (int i = 0; i < stars.Length; i++) stars[i].SetSelected(i + 1 <= rating);
    }

    private async Task SubmitAsync()
    {
        if (!attached || surface.Closing || !IsReady) return;
        submitting = true;
        failed = false;
        RefreshState(true);
        try
        {
            var response = await runtime.SubmitRatingAsync(rating, AppIdentity.Name, AppIdentity.VersionName,
                AppIdentity.VersionCode, nameField.Text ?? "", emailField.Text ?? "", commentField.Text ?? "");
            if (!response.Accepted)
            {
                failed = true;
                submitting = false;
                RefreshState(true);
                return;
            }
            submitted = true;
            submitting = false;
            SubmissionMessage? message = null;
            try
            {
                if (attached && !surface.Closing && response.Message is { } received &&
                    runtime.ClaimSubmissionMessage(received.Id)) message = received;
            }
            catch (Exception) { message = null; }
            RefreshState(true);
            if (attached && !surface.Closing) onSubmitted?.Invoke(message);
        }
        catch (Exception)
        {
            failed = true;
            submitting = false;
            RefreshState(true);
        }
    }

    private void RefreshState(bool animate)
    {
        errorBlock.IsVisible = failed;
        submitContent.Update(submitting ? spinner : submitted ? successLabel : submitLabel);
        if (attached) AnimateColors(IsReady, animate);
        else Snapshot();
    }

    private Color ResourceColor(string key)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var value) && value is ISolidColorBrush brush)
            return brush.Color;
        return Colors.Transparent;
    }

    // Snapping covers construction, first attach and theme swaps where no tween is wanted.
    private void Snapshot()
    {
        colorClock?.Stop();
        bool ready = IsReady;
        background = ResourceColor(ready ? "Primary" : "DisabledFill");
        foreground = ResourceColor(ready ? "OnPrimary" : "DisabledInk");
        PaintButtonColors();
    }

    private void AnimateColors(bool ready, bool animate)
    {
        Color toBackground = ResourceColor(ready ? "Primary" : "DisabledFill");
        Color toForeground = ResourceColor(ready ? "OnPrimary" : "DisabledInk");
        colorClock?.Stop();
        if (!animate || reduced() || (background == toBackground && foreground == toForeground))
        {
            background = toBackground;
            foreground = toForeground;
            PaintButtonColors();
            return;
        }
        Color fromBackground = background, fromForeground = foreground;
        var ease = MotionClock.Standard;
        long started = Stopwatch.GetTimestamp();
        colorClock = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 300);
            double progress = ease.Ease(elapsed);
            background = Lerp(fromBackground, toBackground, progress);
            foreground = Lerp(fromForeground, toForeground, progress);
            PaintButtonColors();
            if (elapsed >= 1) colorClock?.Stop();
        });
        colorClock.Start();
    }

    private static Color Lerp(Color from, Color to, double progress) => Color.FromArgb(
        (byte)Math.Round(from.A + (to.A - from.A) * progress), (byte)Math.Round(from.R + (to.R - from.R) * progress),
        (byte)Math.Round(from.G + (to.G - from.G) * progress), (byte)Math.Round(from.B + (to.B - from.B) * progress));

    private void PaintButtonColors()
    {
        var backgroundBrush = new SolidColorBrush(background);
        var foregroundBrush = new SolidColorBrush(foreground);
        submit.Background = backgroundBrush;
        submit.Foreground = foregroundBrush;
        spinner.Foreground = foregroundBrush;
        submitLabel.Foreground = foregroundBrush;
        successLabel.Foreground = foregroundBrush;
    }

    private sealed class StarButton : MaterialButton
    {
        public int Index { get; }
        private readonly MaterialIcon icon;
        private readonly Func<bool> reduced;
        private double scale = 1;
        private bool selected;
        private FrameTimer? clock;

        public StarButton(int index, Func<bool> reduced)
        {
            Index = index;
            this.reduced = reduced;
            Name = "RatingStar" + index;
            Width = 52; Height = 52; MinWidth = 0; MinHeight = 0; Padding = default;
            CornerRadius = new CornerRadius(26);
            HorizontalAlignment = HorizontalAlignment.Center; VerticalAlignment = VerticalAlignment.Center;
            icon = new MaterialIcon { Width = 36, Height = 36, Data = StreamGeometry.Parse(RoundedIcons.StarBorder),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = RelativePoint.Center, RenderTransform = new ScaleTransform(1, 1) };
            Content = icon;
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("StarIdleInk"));
            AutomationProperties.SetName(this, Get("%1$d star(s)").Replace("%1$d", index.ToString()));
            PropertyChanged += (_, change) => { if (change.Property == IsPressedProperty) AnimateScale(); };
        }

        public void SetSelected(bool value)
        {
            if (selected == value) return;
            selected = value;
            icon.Data = StreamGeometry.Parse(selected ? RoundedIcons.Star : RoundedIcons.StarBorder);
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(selected ? "Primary" : "StarIdleInk"));
            AnimateScale();
        }

        private void AnimateScale()
        {
            double target = IsPressed ? .85 : selected ? 1.15 : 1;
            clock?.Stop();
            if (reduced() || Math.Abs(scale - target) < .001)
            {
                scale = target;
                ApplyScale();
                return;
            }
            double from = scale;
            var ease = MotionClock.Standard;
            long started = Stopwatch.GetTimestamp();
            clock = new FrameTimer(this, () =>
            {
                double elapsed = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 150);
                scale = from + (target - from) * ease.Ease(elapsed);
                ApplyScale();
                if (elapsed >= 1) clock?.Stop();
            });
            clock.Start();
        }

        private void ApplyScale()
        {
            if (icon.RenderTransform is ScaleTransform transform) transform.ScaleX = transform.ScaleY = scale;
        }
    }
}
