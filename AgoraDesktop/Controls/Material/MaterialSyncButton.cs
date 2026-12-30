using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// SettingsModelsPage.kt crossfades just the headline and leading icon together.
internal sealed class MaterialSyncButton : MaterialButton
{

    private readonly TextBlock idle;
    private readonly TextBlock busy;
    private readonly MaterialIcon refresh = new() { Width = 24, Height = 24, Data = StreamGeometry.Parse(SettingsControls.RefreshIcon) };
    private readonly MaterialCircularProgress spinner;
    private readonly FrameTimer clock;
    private readonly Avalonia.Animation.Easings.SplineEasing easing = MotionClock.Standard;
    private double from, target;
    private long started;

    public MaterialSyncButton(string name, string title, string busyTitle, string summary, string spinnerName,
        bool syncing, bool reduced, double? previous = null)
    {
        Name = name;
        idle = Headline(title);
        busy = Headline(busyTitle);
        Padding = new Thickness(16);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        this.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));

        spinner = new MaterialCircularProgress(24, 2.5, reduced) { Name = spinnerName };
        spinner.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        refresh.Bind(MaterialIcon.ForegroundProperty, this.GetResourceObservable("Primary"));
        var leading = new Grid { Width = 24, Height = 24, Children = { refresh, spinner } };
        var description = new TextBlock
        {
            Text = UiText.Get(summary),
            FontSize = 14, LineHeight = 16, TextWrapping = TextWrapping.Wrap
        };
        description.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        var labels = new StackPanel { Children = { new CrossfadeSurface(new Grid { Children = { idle, busy } }), description } };
        Grid.SetColumn(labels, 1);
        Content = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*"), ColumnSpacing = 16, Children = { new CrossfadeSurface(leading), labels } };

        clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => clock.Stop();
        Draw(previous ?? (syncing ? 1 : 0));
        SetSyncing(syncing);
    }

    public double Progress => spinner.Opacity;

    public void SetSyncing(bool syncing)
    {
        AutomationProperties.SetName(this, (syncing ? busy : idle).Text);
        target = syncing ? 1 : 0;
        from = Progress;
        if (from == target) { clock.Stop(); return; }
        spinner.IsPaused = false;
        started = Stopwatch.GetTimestamp();
        clock.Start();
    }

    private void Tick()
    {
        double fraction = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 250);
        Draw(from + (target - from) * easing.Ease(fraction));
        if (fraction >= 1) clock.Stop();
    }

    private void Draw(double progress)
    {
        idle.Opacity = refresh.Opacity = 1 - progress;
        busy.Opacity = spinner.Opacity = progress;
        spinner.IsPaused = progress == 0;
    }

    private static TextBlock Headline(string text) => new()
    {
        Text = UiText.Get(text), FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap
    };
}
