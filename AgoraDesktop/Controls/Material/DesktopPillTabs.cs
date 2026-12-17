using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Android PillTabSwitcher: 44px pills, 220ms color tween and a high-bouncy medium-low spring.
internal sealed class DesktopPillTabs : Grid
{
    private readonly bool reduced;
    private readonly double radius;
    private readonly Button[] buttons;
    private readonly double[,] positions, velocities, targets;
    private readonly FrameTimer clock;
    private long lastTick;
    private bool initialized;
    public bool IsTransitioning => clock.IsEnabled;

    public DesktopPillTabs(string[] titles, string namePrefix, bool reduced, Action<int> selected, double height = 44)
    {
        this.reduced = reduced;
        radius = height / 2;
        ColumnSpacing = 6;
        buttons = new Button[titles.Length];
        positions = new double[titles.Length, 3]; velocities = new double[titles.Length, 3]; targets = new double[titles.Length, 3];
        clock = new FrameTimer(this, Tick);
        for (int index = 0; index < titles.Length; index++)
        {
            int tab = index;
            ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var button = new MaterialButton { Name = namePrefix + titles[index], Content = new TextBlock { Text = titles[index], FontSize = 14,
                LineHeight = 20, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis }, Height = height, MinHeight = height, Padding = new Thickness(12, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (!reduced) button.Transitions = new Transitions
            {
                new BrushTransition { Property = Button.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(220) },
                new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(220) }
            };
            button.Click += (_, _) => selected(tab);
            SetColumn(button, index); Children.Add(button); buttons[index] = button;
        }
        DetachedFromVisualTree += (_, _) => { clock.Stop(); Snap(); };
    }

    public void Select(int index, bool animate = true)
    {
        if (index < 0 || index >= buttons.Length) throw new ArgumentOutOfRangeException(nameof(index));
        for (int tab = 0; tab < buttons.Length; tab++)
        {
            bool active = tab == index; var button = buttons[tab];
            targets[tab, 0] = active ? 1.13 : 1;
            targets[tab, 1] = active || tab == 0 ? radius : 8;
            targets[tab, 2] = active || tab == buttons.Length - 1 ? radius : 8;
            button.Bind(Button.BackgroundProperty, this.GetResourceObservable(active ? "Primary" : "SurfaceHigh"));
            button.Bind(Button.ForegroundProperty, this.GetResourceObservable(active ? "OnPrimary" : "Muted"));
            ((TextBlock)button.Content!).FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }
        if (!initialized || reduced || !animate) { initialized = true; clock.Stop(); Snap(); return; }
        if (!clock.IsEnabled) { lastTick = Stopwatch.GetTimestamp(); clock.Start(); }
    }

    private void Snap()
    {
        for (int tab = 0; tab < buttons.Length; tab++)
            for (int field = 0; field < 3; field++) { positions[tab, field] = targets[tab, field]; velocities[tab, field] = 0; }
        Paint();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (double)(now - lastTick) / Stopwatch.Frequency; lastTick = now;
        bool settled = true;
        for (int tab = 0; tab < buttons.Length; tab++)
            for (int field = 0; field < 3; field++)
            {
                // Compose Spring.StiffnessMediumLow=400 and DampingRatioHighBouncy=0.2.
                double displacement = positions[tab, field] - targets[tab, field], velocity = velocities[tab, field];
                double frequency = Math.Sqrt(384), coefficient = (velocity + 4 * displacement) / frequency;
                double cosine = Math.Cos(frequency * dt), sine = Math.Sin(frequency * dt), decay = Math.Exp(-4 * dt);
                double position = displacement * cosine + coefficient * sine;
                positions[tab, field] = targets[tab, field] + decay * position;
                velocities[tab, field] = decay * (-4 * position + frequency * (coefficient * cosine - displacement * sine));
                double threshold = field == 0 ? .001 : .01;
                settled &= Math.Abs(positions[tab, field] - targets[tab, field]) < threshold && Math.Abs(velocities[tab, field]) < threshold * 62.5;
            }
        if (settled) { clock.Stop(); Snap(); } else Paint();
    }

    private void Paint()
    {
        for (int tab = 0; tab < buttons.Length; tab++)
        {
            ColumnDefinitions[tab].Width = new GridLength(Math.Max(.01, positions[tab, 0]), GridUnitType.Star);
            double start = Math.Clamp(positions[tab, 1], 8, 22), end = Math.Clamp(positions[tab, 2], 8, 22);
            buttons[tab].CornerRadius = new CornerRadius(start, end, end, start);
        }
    }
}
