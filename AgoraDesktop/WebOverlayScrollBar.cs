using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

/// <summary>
/// webui material/scrollbar.js plus style-message-controls.css: one floating 12px bar owns
/// paint and pointer input for its scrollable host while the native bar hides without a
/// layout gutter. The thumb is a 4px pill (minimum 28px long) that widens to 7px on hover or
/// drag, painted in the outline ink at 42/68/92% for idle/hover/drag; the bar fades in over
/// 200ms linear. Wheel over the bar is forwarded to the host's smoothing.
/// </summary>
public sealed class WebOverlayScrollBar : Border
{
    private const double BarWidth = 12;

    public static readonly StyledProperty<Color> InkProperty =
        AvaloniaProperty.Register<WebOverlayScrollBar, Color>(nameof(Ink), Colors.Transparent);
    public Color Ink { get => GetValue(InkProperty); set => SetValue(InkProperty, value); }

    private readonly ScrollViewer _host;
    private readonly Border _thumb;
    private readonly Func<bool>? _reduced;
    private bool _hostHover, _barHover, _dragging;
    private double _dragStartY, _dragStartPosition, _thumbTop, _thumbSize = 28;
    private Color _outline = Colors.Gray;

    /// <summary>Hides the host's native bar, overlays this bar on the host's parent and returns it.</summary>
    public static WebOverlayScrollBar Attach(ScrollViewer host, Func<bool>? reduced = null)
    {
        var bar = new WebOverlayScrollBar(host, reduced);
        host.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        if (host.Parent is Panel parent)
        {
            if (host.Parent is Grid grid)
            {
                Grid.SetRow(bar, Grid.GetRow(host));
                Grid.SetColumn(bar, Grid.GetColumn(host));
            }
            parent.Children.Add(bar);
        }
        return bar;
    }

    private WebOverlayScrollBar(ScrollViewer host, Func<bool>? reduced)
    {
        _host = host;
        _reduced = reduced;
        Width = BarWidth;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Background = Brushes.Transparent;
        IsHitTestVisible = false;
        Opacity = 0;
        _thumb = new Border { CornerRadius = new CornerRadius(999), Width = 4, Height = 28,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(_outline) };
        Child = _thumb;
        if (reduced?.Invoke() != true)
        {
            Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200) },
                new ColorTransition { Property = InkProperty, Duration = TimeSpan.FromMilliseconds(150) }
            };
            _thumb.Transitions = new Transitions
            {
                new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(150),
                    Easing = MotionClock.Bezier(.2, 0, 0, 1) }
            };
        }
        PropertyChanged += (_, change) =>
        {
            if (change.Property == InkProperty) _thumb.Background = new SolidColorBrush(Ink);
        };
        _host.PropertyChanged += (_, change) =>
        {
            if (change.Property == ScrollViewer.OffsetProperty || change.Property == ScrollViewer.ExtentProperty
                || change.Property == ScrollViewer.ViewportProperty) Paint();
            if (change.Property == BoundsProperty) Place();
        };
        _host.SizeChanged += (_, _) => Place();
        AttachedToVisualTree += (_, _) => { Place(); Paint(); };
        _host.PointerEntered += (_, _) => { _hostHover = true; UpdateVisibility(); };
        _host.PointerExited += (_, _) => { _hostHover = false; UpdateVisibility(); };
        PointerEntered += (_, _) => { _barHover = true; UpdateVisibility(); };
        PointerExited += (_, _) => { _barHover = false; UpdateVisibility(); };
        AddHandler(PointerPressedEvent, OnPressed);
        AddHandler(PointerMovedEvent, OnMoved);
        AddHandler(PointerReleasedEvent, OnReleased);
        AddHandler(PointerCaptureLostEvent, OnReleased);
        AddHandler(PointerWheelChangedEvent, OnWheel);
        host.GetResourceObservable("Outline").Subscribe(new InkObserver(color => { _outline = color; Paint(); }));
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !Scrollable()) return;
        e.Handled = true;
        SmoothScroll.Stop(_host);
        double y = e.GetPosition(this).Y;
        if (y < _thumbTop - 8 || y > _thumbTop + _thumbSize + 8)
        {
            // A press off the thumb jumps the track centre to the pointer, exactly as scrollbar.js.
            double travel = _host.Viewport.Height - _thumbSize;
            double scrollable = _host.Extent.Height - _host.Viewport.Height;
            if (travel > 0 && scrollable > 0) ScrollTo((y - _thumbSize / 2) / travel * scrollable);
        }
        _dragging = true;
        _dragStartY = y;
        _dragStartPosition = _host.Offset.Y;
        e.Pointer.Capture(this);
        UpdateVisibility();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;
        double travel = _host.Viewport.Height - _thumbSize;
        double scrollable = _host.Extent.Height - _host.Viewport.Height;
        if (scrollable <= 0 || travel <= 0) return;
        ScrollTo(_dragStartPosition + (e.GetPosition(this).Y - _dragStartY) / travel * scrollable);
        e.Handled = true;
    }

    private void OnReleased(object? sender, RoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        UpdateVisibility();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!Scrollable()) return;
        SmoothScroll.OverlayWheel(_host, e, _reduced);
        e.Handled = true;
    }

    private void ScrollTo(double y)
    {
        double scrollable = Math.Max(0, _host.Extent.Height - _host.Viewport.Height);
        _host.Offset = new Vector(_host.Offset.X, Math.Clamp(y, 0, scrollable));
    }

    private bool Scrollable()
    {
        double viewport = _host.Viewport.Height;
        return viewport > 0 && _host.Extent.Height - viewport > 1;
    }

    private void Place()
    {
        // scrollbar.js place(): the bar hugs the host's right edge without reserving content width.
        var bounds = _host.Bounds;
        Margin = new Thickness(bounds.Right - BarWidth, bounds.Top, 0, 0);
        Height = Math.Max(0, bounds.Height);
    }

    private void Paint()
    {
        double viewport = _host.Viewport.Height;
        double content = _host.Extent.Height;
        double scrollable = content - viewport;
        bool hot = _hostHover || _barHover || _dragging;
        _thumb.Width = hot ? 7 : 4;
        Ink = Alpha(_dragging ? .92 : hot ? .68 : .42);
        if (viewport > 0 && scrollable > 1)
        {
            double size = Math.Min(viewport, Math.Max(28, viewport * viewport / content));
            double offset = Math.Clamp(_host.Offset.Y, 0, scrollable);
            _thumbSize = size;
            _thumbTop = offset / scrollable * (viewport - size);
            _thumb.Height = size;
            _thumb.Margin = new Thickness(0, _thumbTop, 0, 0);
        }
        UpdateVisibility();
    }

    private Color Alpha(double factor) =>
        Color.FromArgb((byte)Math.Round(_outline.A * factor), _outline.R, _outline.G, _outline.B);

    private void UpdateVisibility()
    {
        bool shown = Scrollable() && (_hostHover || _barHover || _dragging);
        IsHitTestVisible = shown;
        Opacity = shown ? 1 : 0;
    }

    private sealed class InkObserver(Action<Color> next) : IObserver<object?>
    {
        public void OnNext(object? value)
        {
            if (value is ISolidColorBrush brush) next(brush.Color);
            else if (value is Color color) next(color);
        }
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}