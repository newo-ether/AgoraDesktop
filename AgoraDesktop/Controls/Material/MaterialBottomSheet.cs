using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Settings option sheets and the expandable chat sheet use the same damped spring.
internal static class MaterialSheetMotion
{
    public static bool Advance(ref double position, ref double velocity, double target, double seconds)
    {
        double elapsed = Math.Clamp(seconds, 0, .05);
        int steps = Math.Max(1, (int)Math.Ceiling(elapsed / .004));
        double dt = elapsed / steps;
        for (int i = 0; i < steps; i++)
        {
            velocity += (350 * (target - position) - 2 * .9 * Math.Sqrt(350) * velocity) * dt;
            position += velocity * dt;
        }
        if (Math.Abs(target - position) >= .001 || Math.Abs(velocity) >= .001) return false;
        position = target;
        velocity = 0;
        return true;
    }
}

internal sealed class MaterialBottomSheet : MaterialPageDialog
{
    private readonly TranslateTransform offset = new();
    private readonly FrameTimer timer;
    private double fraction, velocity, destination, dragFraction;
    private double? dragStart;
    private long last;
    private Action? done;

    internal MaterialBottomSheet(string title, bool reduced) : base(UiText.Get(title), reduced)
    {
        ClipToBounds = true;
        timer = new FrameTimer(this, Tick);
        PreferredWidth = 640;
        Surface.VerticalAlignment = VerticalAlignment.Bottom;
        Surface.CornerRadius = new CornerRadius(28, 28, 0, 0);
        Surface.RenderTransform = offset;
        Section.Margin = new Thickness(0, 0, 0, 24);
        Heading.FontSize = 22;
        Heading.LineHeight = 28;
        Heading.Margin = new Thickness(24, 8, 24, 16);
        var mark = new Border { Width = 32, Height = 4, CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        mark.Bind(Border.BackgroundProperty, this.GetResourceObservable("Muted"));
        var handle = new Border { Name = "SheetHandle", Height = 48, Child = mark, Background = Brushes.Transparent };
        Section.Children.Insert(0, handle);
        handle.PointerPressed += (_, e) =>
        {
            if (IsClosing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            timer.Stop();
            dragStart = e.GetPosition(this).Y;
            dragFraction = fraction;
            velocity = 0;
            e.Pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (IsClosing || dragStart is not { } y) return;
            fraction = Math.Clamp(dragFraction + (y - e.GetPosition(this).Y) / Math.Max(1, Surface.Bounds.Height), 0, 1);
            Draw();
        };
        handle.PointerReleased += (_, e) =>
        {
            if (dragStart is null) return;
            dragStart = null;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (IsClosing) return;
            if (CanDismiss && fraction < dragFraction - .25) Dismiss();
            else Animate(false);
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (dragStart == null || IsClosing) return;
            dragStart = null;
            Animate(false);
        };
        Surface.SizeChanged += (_, _) => Draw();
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }

    internal void AddOption(string name, string title, string description, string icon, string result)
    {
        var row = DesktopSettingsPage.Row(name, UiText.Get(title), UiText.Get(description), icon,
            () => Dismiss(result), tonal: false);
        row.Margin = new Thickness(8, 0);
        row.Padding = new Thickness(8, 16);
        row.CornerRadius = new CornerRadius(24);
        Section.Children.Add(row);
    }

    protected override void Resize()
    {
        Surface.Width = Math.Min(PreferredWidth, Bounds.Width);
        Surface.MaxHeight = Math.Max(0, Bounds.Height - 24);
    }

    protected override void Animate(bool closing, Action? finish = null)
    {
        timer.Stop();
        destination = closing ? 0 : 1;
        done = finish;
        if (_reduced)
        {
            fraction = destination;
            Complete();
            return;
        }
        if (closing) velocity = Math.Min(0, velocity);
        last = Stopwatch.GetTimestamp();
        Draw();
        timer.Start();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        bool finished = MaterialSheetMotion.Advance(ref fraction, ref velocity, destination,
            (now - last) / (double)Stopwatch.Frequency);
        last = now;
        if (finished) Complete();
        else Draw();
    }

    private void Draw()
    {
        double progress = Math.Clamp(fraction, 0, 1);
        offset.Y = Surface.Bounds.Height * (1 - progress);
        Surface.Opacity = progress == 0 ? 0 : 1;
        _scrim.Opacity = progress;
    }

    private void Complete()
    {
        timer.Stop();
        Draw();
        var finish = done;
        done = null;
        finish?.Invoke();
    }
}
