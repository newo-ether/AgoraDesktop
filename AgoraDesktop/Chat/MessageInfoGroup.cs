using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// InfoGroup's fixed-width header and bottom-aligned reveal follow messages.js/style.css.
public sealed class MessageInfoGroup : Panel
{
    private readonly SegmentAppearance _appearance;
    private readonly GroupLayout _layout;
    private readonly TextBlock _title;
    private readonly CrossfadeText _titleStack;
    private readonly MaterialIcon _icon;
    private Action<string>? _openSheet;
    private readonly Border _iconSlot;
    private readonly Panel _iconHost;
    private MaterialCircularProgress? _loading;
    private Control? _slotChild;
    private Control? _slotOutgoing;
    private long _slotStarted;
    private double _slotFromIn;
    private double _slotFromOut;
    private readonly FrameTimer _slotClock;
    private DispatcherTimer? _titleTimer;
    private long? _liveBase;
    private long? _liveSampledAt;
    private long _sampledAt;
    private readonly Border _reveal;
    private readonly StackPanel _items;
    private readonly RotateTransform _rotation = new();
    private bool _reducedMotion;
    private readonly Action<bool> _changed;
    private static readonly SplineEasing RevealEase = MotionClock.Standard;
    private static readonly SplineEasing WidthEase = MotionClock.LinearOutSlowIn;
    private readonly FrameTimer _motion;
    private double _progress, _fromProgress, _fromAngle;
    private double _width, _fromWidth, _targetWidth = double.NaN;
    private long _revealStarted, _widthStarted;
    private bool _retargetWidth;
    private bool _expanded;
    private string _geometrySource;
    private double _geometryViewport;
    public bool Expanded => _expanded;

    public MessageInfoGroup(string title, string geometry, double viewport, IReadOnlyList<Control> items,
        bool expanded, bool reducedMotion, Action<bool> changed, Action<string>? openSheet = null, bool entering = false,
        bool loading = false, long? liveBase = null, long? liveSampledAt = null)
    {
        _expanded = expanded && openSheet is null;
        _progress = _expanded ? 1 : 0;
        _reducedMotion = reducedMotion;
        _changed = changed;
        _openSheet = openSheet;
        _geometrySource = geometry;
        _geometryViewport = viewport;
        _titleStack = new CrossfadeText(title, 13, 18, FontWeight.SemiBold, "InfoGroupTitle");
        _title = _titleStack.Current;
        _icon = new MaterialIcon { Width = 18, Height = 18, Viewport = viewport, Data = StreamGeometry.Parse(geometry) };
        _iconHost = new Panel();
        _slotClock = new FrameTimer(_iconHost, TickSlot);
        _iconSlot = new Border { Width = 18, Height = 18, Child = new CrossfadeSurface(_iconHost) };
        UpdateActivity(title, loading, liveBase, liveSampledAt);
        var headerContent = new Grid { ColumnDefinitions = new ColumnDefinitions("18,8,*"), Children = { _iconSlot } };
        Grid.SetColumn(_titleStack, 2); headerContent.Children.Add(_titleStack);
        var header = new MaterialButton { Name = "ThinkingGroup", Content = headerContent,
            Padding = new Thickness(12, 10, 34, 10), MinHeight = 38, CornerRadius = new CornerRadius(18),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        header.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, this.GetResourceObservable("CardInk"));
        var disclosure = new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse("M8.12 9.29 L12 13.17 L15.88 9.29 C16.27 8.9 16.9 8.9 17.29 9.29 C17.68 9.68 17.68 10.31 17.29 10.7 L12.7 15.29 C12.31 15.68 11.68 15.68 11.29 15.29 L6.7 10.7 C6.31 10.31 6.31 9.68 6.7 9.29 C7.09 8.91 7.73 8.9 8.12 9.29 z"),
            IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 8, 0),
            RenderTransform = _rotation, RenderTransformOrigin = RelativePoint.Center };
        disclosure.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, this.GetResourceObservable("DisclosureInk"));
        _items = new StackPanel { Name = "InfoGroupItems" };
        _items.Children.Add(new Border { Height = 2 });
        SetItems(items);
        _reveal = new Border { ClipToBounds = true, Child = new BottomReveal { Child = _items },
            Opacity = _progress, IsHitTestVisible = _expanded };
        KeyboardNavigation.SetTabNavigation(_reveal, _expanded ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
        _layout = new GroupLayout(header, _reveal, disclosure);
        var surface = new Border { Name = "InfoGroupSurface", CornerRadius = new CornerRadius(18),
            ClipToBounds = true, Child = _layout };
        surface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal2"));
        _appearance = new SegmentAppearance(surface, entering, false, reducedMotion);
        Children.Add(_appearance);
        _rotation.Angle = openSheet is not null ? -90 : expanded ? 180 : 0;
        header.Click += (_, e) =>
        {
            e.Handled = true;
            if (_openSheet is not null) _openSheet(_titleStack.Text); else SetExpanded(!_expanded);
        };
        _motion = new FrameTimer(this, Tick);
        AttachedToVisualTree += (_, _) =>
        {
            if (_revealStarted != 0 || _widthStarted != 0) { Tick(); Resume(); }
            if (_slotStarted != 0) { TickSlot(); if (_slotStarted != 0) _slotClock.Start(); }
            if (_liveBase.HasValue) RefreshTitle();
        };
        DetachedFromVisualTree += (_, _) => { _motion.Stop(); _slotClock.Stop(); _titleTimer?.Stop(); };
    }

    private void UpdateActivity(string title, bool loading, long? liveBase, long? liveSampledAt)
    {
        SetSlotChild(loading ? _loading ??= new MaterialCircularProgress(16, 2, _reducedMotion) : _icon);
        if (liveBase is null)
        {
            _liveBase = null;
            _liveSampledAt = null;
            _titleTimer?.Stop();
            _titleStack.Update(title, !_reducedMotion);
            return;
        }
        // A partial snapshot without timing starts at zero. Receiving another
        // token with the same baseline must not reset the elapsed time.
        if (_liveBase == liveBase && _liveSampledAt == liveSampledAt) return;
        _liveBase = liveBase;
        _liveSampledAt = liveSampledAt;
        _sampledAt = liveSampledAt ?? Environment.TickCount64;
        if (_titleTimer is null)
        {
            _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _titleTimer.Tick += (_, _) => RefreshTitle();
        }
        RefreshTitle();
    }

    // CompactSegmentBlock crossfades the collapsed header icon between spinner and glyph
    // (STATUS_CROSSFADE_DURATION_MS, linear). Mirror that so the swap never pops.
    private void SetSlotChild(Control target)
    {
        if (ReferenceEquals(_slotChild, target)) return;
        Control? previousOutgoing = _slotOutgoing;
        bool reversing = _slotStarted != 0 && ReferenceEquals(previousOutgoing, target);
        _slotClock.Stop();
        _slotStarted = 0;
        _slotOutgoing = null;
        Control? old = _slotChild;
        _slotChild = target;
        _iconHost.Children.Clear();
        if (old is null || _reducedMotion)
        {
            target.Opacity = 1;
            _iconHost.Children.Add(target);
            return;
        }
        _slotOutgoing = old;
        _slotFromOut = old.Opacity;
        _slotFromIn = reversing ? target.Opacity : 0;
        target.Opacity = _slotFromIn;
        _iconHost.Children.Add(old);
        _iconHost.Children.Add(target);
        _slotStarted = Stopwatch.GetTimestamp();
        _slotClock.Start();
    }

    private void TickSlot()
    {
        if (_slotStarted == 0 || _slotChild is not { } incoming)
        {
            _slotClock.Stop();
            return;
        }
        double progress = Math.Min(1, Stopwatch.GetElapsedTime(_slotStarted).TotalMilliseconds / 280.0);
        incoming.Opacity = _slotFromIn + (1 - _slotFromIn) * progress;
        if (_slotOutgoing is { } outgoing) outgoing.Opacity = _slotFromOut * (1 - progress);
        if (progress < 1) return;
        _slotClock.Stop();
        _slotStarted = 0;
        _slotOutgoing = null;
        incoming.Opacity = 1;
        _iconHost.Children.Clear();
        _iconHost.Children.Add(incoming);
    }

    private void RefreshTitle()
    {
        if (_liveBase is not long baseline) return;
        long elapsed = baseline + Math.Max(0L, Environment.TickCount64 - _sampledAt);
        _titleStack.Update(Agora.Execution.ToolCards.Duration(elapsed, true, UiText.Language), !_reducedMotion);
        if (VisualRoot is null) return;
        // The row is reattached on every stream update. Schedule the next
        // second boundary, not a fresh second from the latest token.
        _titleTimer!.Interval = TimeSpan.FromMilliseconds(1000 - elapsed % 1000);
        _titleTimer.Start();
    }

    private void SetItems(IReadOnlyList<Control> items)
    {
        // Streaming normally changes only the last item's text. Keep the existing
        // wrappers attached so the appearance animation and keyboard focus survive.
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (_items.Children.Count > i + 1 && ReferenceEquals(_items.Children[i + 1], item)) continue;
            if (item.Parent is Panel parent) parent.Children.Remove(item);
            else if (item.Parent is Decorator owner) owner.Child = null;
            _items.Children.Insert(i + 1, item);
        }
        while (_items.Children.Count > items.Count + 1) _items.Children.RemoveAt(_items.Children.Count - 1);
    }

    public void Update(string title, string geometry, double viewport, IReadOnlyList<Control> items, Action<string>? openSheet,
        bool loading, long? liveBase, long? liveSampledAt, bool reducedMotion)
    {
        if (_reducedMotion != reducedMotion)
        {
            _reducedMotion = reducedMotion;
            _loading?.SetReducedMotion(reducedMotion);
            if (reducedMotion)
            {
                _widthStarted = 0;
                _width = _targetWidth;
                _progress = _expanded ? 1 : 0;
                _rotation.Angle = TargetAngle;
            }
        }
        UpdateActivity(title, loading, liveBase, liveSampledAt);
        if (_geometrySource != geometry)
        {
            _geometrySource = geometry;
            _icon.Data = StreamGeometry.Parse(geometry);
        }
        if (_geometryViewport != viewport) _icon.Viewport = _geometryViewport = viewport;
        bool changedMode = (_openSheet is null) != (openSheet is null);
        _openSheet = openSheet;
        if (changedMode)
        {
            _expanded = false;
            StartReveal();
        }
        SetItems(items);
        InvalidateMeasure();
    }

    public void SetExpanded(bool expanded)
    {
        if (_expanded == expanded || _openSheet is not null) return;
        _expanded = expanded;
        _changed(expanded);
        StartReveal();
    }

    private double TargetAngle => _openSheet is not null ? -90 : _expanded ? 180 : 0;

    private void StartReveal()
    {
        _reveal.IsHitTestVisible = _expanded;
        KeyboardNavigation.SetTabNavigation(_reveal, _expanded ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
        if (!_expanded && _reveal.IsKeyboardFocusWithin) _layout.Children[0].Focus();
        _fromProgress = _reveal.Opacity;
        _fromAngle = _rotation.Angle;
        _revealStarted = Stopwatch.GetTimestamp();
        _retargetWidth = true;
        if (_reducedMotion)
        {
            _progress = _expanded ? 1 : 0;
            _rotation.Angle = TargetAngle;
        }
        InvalidateMeasure();
        Resume();
    }

    private void Resume()
    {
        if ((_revealStarted != 0 || _widthStarted != 0) && VisualRoot is not null) _motion.Start();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double Time(long start) => Math.Clamp(Stopwatch.GetElapsedTime(start, now).TotalMilliseconds / 400, 0, 1);
        if (_revealStarted != 0)
        {
            double t = Time(_revealStarted);
            double target = _expanded ? 1 : 0;
            _reveal.Opacity = t == 1 ? target : _fromProgress + (target - _fromProgress) * RevealEase.Ease(t);
            _progress = _reducedMotion ? target : _reveal.Opacity;
            _rotation.Angle = _reducedMotion || t == 1 ? TargetAngle : _fromAngle + (TargetAngle - _fromAngle) * WidthEase.Ease(t);
            if (t == 1) _revealStarted = 0;
        }
        if (_widthStarted != 0)
        {
            double t = Time(_widthStarted);
            _width = t == 1 ? _targetWidth : _fromWidth + (_targetWidth - _fromWidth) * WidthEase.Ease(t);
            if (t == 1) _widthStarted = 0;
        }
        if (_widthStarted == 0 && _revealStarted == 0) _motion.Stop();
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _title.Measure(Size.Infinity);
        double collapsed = Math.Ceiling(_title.DesiredSize.Width) + 78;
        double full = double.IsFinite(availableSize.Width) ? availableSize.Width : collapsed;
        double target = _expanded ? full : Math.Min(full, collapsed);
        if (target != _targetWidth)
        {
            _fromWidth = _width;
            if (double.IsNaN(_targetWidth) || _reducedMotion || _fromWidth == target)
            {
                _width = target;
                _widthStarted = 0;
            }
            else
            {
                _widthStarted = _retargetWidth && _revealStarted != 0 ? _revealStarted : Stopwatch.GetTimestamp();
                Resume();
            }
            _targetWidth = target;
        }
        _retargetWidth = false;
        // BottomReveal reports zero desired height to its parent. Measure the live
        // stack here so an appended segment cannot move on the following delta.
        _items.Measure(new Size(full, double.PositiveInfinity));
        _appearance.Measure(new Size(full, double.PositiveInfinity));
        return new Size(full, 38 + (_items.DesiredSize.Height + 8) * _progress);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Only the outer clip and arrow follow the animated width. The 8 dp
        // expanded padding belongs below the painted surface.
        _layout.ContentWidth = _expanded || _widthStarted != 0 ? finalSize.Width : _targetWidth;
        _appearance.Arrange(new Rect(0, 0, Math.Min(_width, finalSize.Width), Math.Max(38, finalSize.Height - 8 * _progress)));
        return finalSize;
    }

    private sealed class GroupLayout : Panel
    {
        public double ContentWidth { get; set; }

        public GroupLayout(Button header, Border reveal, MaterialIcon arrow)
        {
            Children.Add(header); Children.Add(reveal); Children.Add(arrow);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (var child in Children) child.Measure(availableSize);
            // Do not impose the full content width as a minimum on the clip.
            return new Size(0, 38);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Children[0].Arrange(new Rect(0, 0, ContentWidth, 38));
            Children[1].Arrange(new Rect(0, 38, ContentWidth, Math.Max(0, finalSize.Height - 38)));
            Children[2].Arrange(new Rect(finalSize));
            return finalSize;
        }
    }

    private sealed class BottomReveal : Decorator
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            Child!.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            return new Size(availableSize.Width, 0);
        }
        protected override Size ArrangeOverride(Size finalSize)
        {
            double height = Child!.DesiredSize.Height;
            Child.Arrange(new Rect(0, finalSize.Height - height, finalSize.Width, height));
            return finalSize;
        }
    }
}
