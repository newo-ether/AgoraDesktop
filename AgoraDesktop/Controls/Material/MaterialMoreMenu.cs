using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public sealed record MaterialMenuItem(string Name, string Label, string Geometry, Action Execute,
    bool Enabled = true, bool Destructive = false, Func<bool>? ReadChecked = null, bool KeepOpen = false, Control? Trailing = null,
    Func<bool, string>? SupportingText = null, bool? Selected = null, double IconSize = 24, string? Badge = null, bool PrimaryIcon = false,
    Func<Task>? ExecuteAsync = null)
{
    public bool Section { get; init; }
    public bool WrapLabel { get; init; }
}

// MoreMenu keeps its modal layer until the same scale/alpha springs settle.
public sealed class MaterialMoreMenu : Panel
{
    public Border Surface { get; }
    public IReadOnlyList<Button> Items { get; }
    public bool HasAttachedAnchor => _anchor.IsAttachedToVisualTree();
    private readonly Control _anchor;
    private readonly Point? _anchorPoint;
    private readonly bool _reduced, _above, _matchAnchorWidth;
    private readonly Action<Action?> _exited;
    private readonly ScaleTransform _scale = new(.8, .8);
    private readonly List<MaterialMenuItem> _entries;
    private readonly FrameTimer _clock;
    private double _alpha, _scaleValue = .8, _alphaVelocity, _scaleVelocity;
    private long _lastTick;
    private bool _closing;
    private Action? _pending;

    public MaterialMoreMenu(Control anchor, IEnumerable<MaterialMenuItem> entries, bool reduced, Action<Action?> exited, bool above = false, bool matchAnchorWidth = false, Control? content = null, Point? point = null)
    {
        Name = "MoreMenuLayer";
        _anchor = anchor; _anchorPoint = point; _entries = entries.ToList(); _reduced = reduced; _exited = exited; _above = above; _matchAnchorWidth = matchAnchorWidth;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        var list = new StackPanel();
        var buttons = new List<Button>();
        // Keep the label column fixed even where the leading check is absent.
        bool hasLeadingColumn = _entries.Any(entry => entry.Selected.HasValue || entry.Geometry.Length > 0);
        foreach (var entry in _entries)
        {
            if (entry.Section)
            {
                var heading = new TextBlock { Name = entry.Name, Text = entry.Label, FontSize = 13,
                    LineHeight = 18, FontWeight = FontWeight.Medium, Margin = new Thickness(16, 8),
                    TextWrapping = TextWrapping.Wrap };
                heading.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
                list.Children.Add(heading);
                continue;
            }
            string geometry = entry.Selected == true ? (above ? ChatIcons.Check : RoundedIcons.Check) : entry.Geometry;
            string ink = entry.Destructive ? entry.Enabled ? "Error" : "DisabledErrorInk"
                : !entry.Enabled ? "DisabledMenuIcon" : entry.PrimaryIcon || (entry.Selected == true && !above) ? "Primary" : "Muted";
            var icon = new MaterialIcon { Data = StreamGeometry.Parse(geometry), Width = entry.IconSize, Height = entry.IconSize };
            icon.Bind(MaterialIcon.ForegroundProperty, this.GetResourceObservable(ink));
            var label = new TextBlock { Text = entry.Label, FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = above || entry.WrapLabel ? TextWrapping.Wrap : TextWrapping.NoWrap };
            var body = new Grid { ColumnDefinitions = new ColumnDefinitions(hasLeadingColumn ? "24,12,*,Auto" : "0,0,*,Auto") };
            icon.IsVisible = geometry.Length > 0;
            body.Children.Add(icon);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            if (entry.Badge is { Length: > 0 } badgeText)
            {
                // Compose puts a provider pill 10 dp after the label, inside the same text column.
                var badgeLabel = new TextBlock { Text = badgeText, FontSize = 11, LineHeight = 15,
                    FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
                var badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1),
                    Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = badgeLabel };
                badge.Bind(Border.BackgroundProperty, this.GetResourceObservable("PrimaryContainer"));
                badgeLabel.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnPrimaryContainer"));
                var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { label } };
                Grid.SetColumn(badge, 1);
                header.Children.Add(badge);
                labels.Children.Add(header);
            }
            else labels.Children.Add(label);
            if (entry.SupportingText is { } supportingText)
            {
                var summary = new TextBlock { Name = entry.Name + "Summary", FontSize = 11, LineHeight = 16,
                    FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
                summary.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                var owner = entry.Trailing as ToggleButton;
                void RefreshSummary() => summary.Text = supportingText(owner?.IsChecked == true);
                RefreshSummary();
                if (owner is not null) owner.IsCheckedChanged += (_, _) => RefreshSummary();
                labels.Children.Add(summary);
                // The split label reserves 61 dp at the end, including
                // 4 dp row padding, a 12 dp gap and the 36.4 dp switch.
                if (owner is not null) labels.Margin = new Thickness(0, 4, 8.6, 4);
            }
            Grid.SetColumn(labels, 2);
            body.Children.Add(labels);
            MaterialSwitch? toggle = null;
            if (entry.ReadChecked is not null)
            {
                toggle = new MaterialSwitch(false) { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(toggle, 3); body.Children.Add(toggle);
            }
            if (entry.Trailing is { } trailing && toggle is null)
            {
                trailing.Margin = new Thickness(12, 0, 0, 0); Grid.SetColumn(trailing, 3); body.Children.Add(trailing);
            }
            Button button = entry.ReadChecked is null ? new Button() : new ToggleButton { IsChecked = entry.ReadChecked() };
            button.Name = entry.Name; button.Content = body; button.Height = above || entry.WrapLabel ? double.NaN : 48; button.MinHeight = 48;
            button.Margin = new Thickness(8, 0); button.Padding = new Thickness(4, 0); button.CornerRadius = new CornerRadius(24);
            button.Classes.Add("preview"); button.Classes.Add("webMenuItem"); button.IsEnabled = entry.Enabled;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch; button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Bind(TemplatedControl.ForegroundProperty, this.GetResourceObservable(entry.Destructive
                ? entry.Enabled ? "Error" : "DisabledErrorInk" : entry.Enabled ? "OnSurface" : "DisabledInk"));
            AutomationProperties.SetName(button, entry.Label);
            button.Click += (_, e) =>
            {
                e.Handled = true;
                if (entry.KeepOpen)
                {
                    if (entry.ExecuteAsync is { } runAsync)
                    {
                        // The shared state only changes when the async work
                        // finishes, so refresh the toggle after it settles.
                        _ = RefreshToggleAfterAsync(runAsync, button, entry);
                    }
                    else
                    {
                        entry.Execute();
                        if (entry.ReadChecked is not null)
                        {
                            ((ToggleButton)button).IsChecked = entry.ReadChecked();
                        }
                    }
                }
                else if (above && entry.Selected.HasValue)
                {
                    Close();
                    entry.Execute();
                }
                else Close(entry.Execute);
            };
            buttons.Add(button); list.Children.Add(button);
        }
        Items = buttons;
        Surface = new Border { Name = "MoreMenuSurface", MinWidth = 112, MaxWidth = 280, Padding = new Thickness(0, 8),
            CornerRadius = new CornerRadius(24), Opacity = 0, RenderTransform = _scale,
            BoxShadow = BoxShadows.Parse("0 1 2 0 #4D000000, 0 2 6 2 #26000000"),
            Child = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content ?? list } };
        // Fade the opaque menu and its ink as one layer over the underlying chat.
        RenderOptions.SetRequiresFullOpacityHandling(Surface, true);
        Surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        Children.Add(new Border { Background = Brushes.Transparent }); Children.Add(Surface);
        PointerPressed += (_, e) =>
        {
            if (e.Source is Visual target && (ReferenceEquals(target, Surface) || target.GetVisualAncestors().Contains(Surface))) return;
            Close(); e.Handled = true;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key is Key.Tab or Key.Up or Key.Down or Key.Home or Key.End)
            {
                var enabled = Items.Where(item => item.IsEnabled).ToArray();
                if (enabled.Length > 0)
                {
                    int current = Array.FindIndex(enabled, item => item.IsFocused);
                    int next = e.Key == Key.Home ? 0 : e.Key == Key.End ? enabled.Length - 1 :
                        (current + (e.Key == Key.Up || e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1) + enabled.Length) % enabled.Length;
                    enabled[next].Focus(); enabled[next].BringIntoView();
                }
            }
            e.Handled = true;
        };
        _clock = new FrameTimer(this, Tick);
        AttachedToVisualTree += (_, _) =>
        {
            _lastTick = System.Diagnostics.Stopwatch.GetTimestamp(); _clock.Start();
            Dispatcher.UIThread.Post(() => Items.FirstOrDefault(item => item.IsEnabled)?.Focus(), DispatcherPriority.Loaded);
        };
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    private static async Task RefreshToggleAfterAsync(Func<Task> run, Button button, MaterialMenuItem entry)
    {
        try { await run(); }
        catch { return; }
        if (entry.ReadChecked is not null && button is ToggleButton toggle && toggle.IsAttachedToVisualTree())
            toggle.IsChecked = entry.ReadChecked();
    }

    public void Close(Action? action = null)
    {
        if (_closing) return;
        _closing = true; _pending = action;
        Surface.IsHitTestVisible = false;
        _clock.Start();
    }

    private void Tick()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = Math.Clamp((double)(now - _lastTick) / System.Diagnostics.Stopwatch.Frequency, 0, .05);
        _lastTick = now;
        double targetAlpha = _closing ? 0 : 1, targetScale = _closing ? .8 : 1;
        int steps = Math.Max(1, (int)Math.Ceiling(dt / .002));
        for (int i = 0; i < steps; i++)
        {
            Step(ref _alpha, ref _alphaVelocity, targetAlpha, 3800, 1, dt / steps);
            if (!_reduced) Step(ref _scaleValue, ref _scaleVelocity, targetScale, 1400, .9, dt / steps);
        }
        if (_reduced) _scaleValue = targetScale;
        Surface.Opacity = Math.Clamp(_alpha, 0, 1); _scale.ScaleX = _scale.ScaleY = _scaleValue;
        bool settled = Math.Abs(_alpha - targetAlpha) < .001 && Math.Abs(_alphaVelocity) < .01 &&
            (_reduced || Math.Abs(_scaleValue - targetScale) < .001 && Math.Abs(_scaleVelocity) < .01);
        if (!settled) return;
        Surface.Opacity = targetAlpha; _scale.ScaleX = _scale.ScaleY = targetScale; _clock.Stop();
        if (_closing) _exited(_pending);
    }

    private static void Step(ref double value, ref double velocity, double target, double stiffness, double damping, double dt)
    {
        double omega = Math.Sqrt(stiffness), displacement = value - target;
        double decay = Math.Exp(-damping * omega * dt);
        if (damping == 1)
        {
            double coefficient = velocity + omega * displacement;
            value = target + decay * (displacement + coefficient * dt);
            velocity = decay * (coefficient - omega * (displacement + coefficient * dt));
        }
        else
        {
            double frequency = omega * Math.Sqrt(1 - damping * damping);
            double coefficient = (velocity + damping * omega * displacement) / frequency;
            double cosine = Math.Cos(frequency * dt), sine = Math.Sin(frequency * dt);
            double position = displacement * cosine + coefficient * sine;
            value = target + decay * position;
            velocity = decay * (-damping * omega * position + frequency * (coefficient * cosine - displacement * sine));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Surface.MaxWidth = _matchAnchorWidth ? Math.Max(0, availableSize.Width) : Math.Min(280, Math.Max(0, availableSize.Width - 16));
        Surface.Width = _matchAnchorWidth ? _anchor.Bounds.Width : double.NaN;
        double anchorTop = _anchor.TranslatePoint(_anchorPoint ?? default, this)?.Y ?? availableSize.Height;
        Surface.MaxHeight = _above ? Math.Max(0, anchorTop - 12) : _matchAnchorWidth
            ? Math.Max(0, Math.Max(anchorTop - 48, availableSize.Height - 48 - anchorTop - _anchor.Bounds.Height))
            : Math.Max(0, availableSize.Height - 96);
        Surface.Measure(availableSize);
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Children[0].Arrange(new Rect(finalSize));
        var size = Surface.DesiredSize;
        var point = _anchor.TranslatePoint(_anchorPoint ?? default, this) ?? default;
        double right = point.X + (_anchorPoint is null ? _anchor.Bounds.Width : 0), bottom = point.Y + (_anchorPoint is null ? _anchor.Bounds.Height : 0);
        double x = _above ? Math.Max(8, Math.Min(finalSize.Width - size.Width - 8, point.X)) :
            new[] { point.X, right - size.Width, finalSize.Width - size.Width }
                .FirstOrDefault(value => value >= 0 && value + size.Width <= finalSize.Width);
        double y = _above ? Math.Max(8, point.Y - size.Height - 4) :
            new[] { bottom, point.Y - size.Height, finalSize.Height - size.Height - 48 }
                .Where(value => value >= 48 && value + size.Height <= finalSize.Height - 48)
                .DefaultIfEmpty(Math.Max(0, (finalSize.Height - size.Height) / 2)).First();
        double pivotX = point.X >= x + size.Width ? 1 : right <= x ? 0 :
            ((Math.Max(point.X, x) + Math.Min(right, x + size.Width)) / 2 - x) / size.Width;
        double pivotY = y >= bottom ? 0 : y + size.Height <= point.Y ? 1 :
            ((Math.Max(point.Y, y) + Math.Min(bottom, y + size.Height)) / 2 - y) / size.Height;
        Surface.RenderTransformOrigin = new RelativePoint(pivotX, pivotY, RelativeUnit.Relative);
        Surface.Arrange(new Rect(new Point(x, y), size));
        return finalSize;
    }
}
