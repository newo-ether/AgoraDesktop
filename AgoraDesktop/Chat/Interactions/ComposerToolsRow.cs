using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AgoraDesktop;

// tools-row.js owns horizontal placement and the maximum lift. Only the individual
// tool-item.js visuals fade linearly. Interactions own their own fold geometry.
public sealed class ComposerToolsRow : Panel
{
    internal enum PlanSlot { Todo, Goal }
    internal sealed record Capsule(string Key, string Revision, Func<Control> Create, PlanSlot? Slot = null);
    private sealed class Item(string key, string revision, Control visual, PlanSlot? slot)
    {
        public readonly string Key = key;
        public readonly PlanSlot? Slot = slot;
        public string Revision = revision;
        public Control Visual = visual;
        public double Progress, From, Target = 1;
        public long Start = Stopwatch.GetTimestamp();
        public double Left = double.NaN, PaintedWidth, Delta;
        public long Shift;
    }

    private readonly List<Item> _items = [];
    private readonly FrameTimer _clock;
    private bool _reduce, _arrangeChanged, _expanded;
    private double _offset, _limit, _to, _origin, _edgeLeft, _edgeRight;
    private long _scroll, _edgeTime;
    private double _leftFrom, _rightFrom, _leftTo, _rightTo;
    private string? _family;
    private bool _opening;
    private long _entrance;
    private Capsule[]? _waiting;
    private Capsule[]? _pendingPlans;
    private Point? _press;
    private double _pressedOffset;
    private bool _drag;
    internal double Lift { get; private set; }
    internal double Inset { get; private set; }
    internal event Action? LiftChanged;
    private InteractionAppearance? Interaction => Children.OfType<InteractionAppearance>().FirstOrDefault();

    public ComposerToolsRow()
    {
        ClipToBounds = true;
        _clock = new(this, Tick);
        DetachedFromVisualTree += (_, _) => _clock.Stop();
        AddHandler(PointerPressedEvent, Pressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, Moved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, Released, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    internal void Update(string family, Capsule[] latest, bool reduced)
    {
        _reduce = reduced;
        if (_family != family)
        {
            _family = family;
            _scroll = 0;
            _opening = true;
            _entrance = 0;
            if (_items.Count != 0) _waiting = latest;
        }
        if (_waiting != null)
        {
            _waiting = latest;
            latest = [];
        }
        // A plan has one visual slot across owners. Keep its old payload through
        // exit, then reconcile the latest request without delaying retained agents.
        _pendingPlans = null;
        bool Blocked(Capsule c) => c.Slot != null && _items.Any(i => i.Slot == c.Slot && i.Key != c.Key);
        if (latest.Any(Blocked))
        {
            _pendingPlans = latest;
            latest = latest.Where(c => !Blocked(c)).ToArray();
        }
        // tools-row.js reserves all slots before the first frame of a new family.
        // Keep the outgoing track in place until the last item finishes leaving.
        bool enter = _opening && _waiting == null;
        if (enter)
        {
            _opening = false;
            _offset = 0;
            _entrance = latest.Length != 0 && Interaction == null ? Stopwatch.GetTimestamp() : 0;
            RenderTransformOrigin = new RelativePoint(.5, 1, RelativeUnit.Relative);
            PaintEntrance(_entrance == 0 ? 1 : 0);
        }
        var changed = false;
        foreach (var item in _items)
        {
            var target = latest.Any(c => c.Key == item.Key) ? 1 : 0;
            if (target == item.Target) continue;
            item.From = item.Progress; item.Target = target; item.Start = Stopwatch.GetTimestamp();
            item.Visual.IsHitTestVisible = target > 0;
            changed = true;
        }
        for (int i = 0; i < latest.Length; i++)
        {
            var data = latest[i];
            var item = _items.Find(x => x.Key == data.Key);
            if (item?.Revision == data.Revision) continue;
            var next = data.Create();
            if (item == null)
            {
                item = new Item(data.Key, data.Revision, next, data.Slot);
                if (enter) item.Progress = 1;
                var previousKey = i > 0 ? latest[i - 1].Key : null;
                _items.Insert(_items.FindIndex(x => x.Key == previousKey) + 1, item);
            }
            else
            {
                if (item.Visual is ToolCapsule previous && next is ToolCapsule replacement)
                {
                    previous.ChangeTo(replacement);
                    item.Revision = data.Revision;
                    changed = true;
                    continue;
                }
                Children.Remove(item.Visual); item.Visual = next; item.Revision = data.Revision;
            }
            next.Opacity = item.Progress;
            next.RenderTransformOrigin = new RelativePoint(.5, 1, RelativeUnit.Relative);
            Children.Add(next);
            changed = true;
        }
        if (changed)
        {
            IsVisible = true;
            _arrangeChanged = true;
            InvalidateMeasure();
            _clock.Start();
        }
        else if (Children.Count == 0) IsVisible = false;
    }

    private static double Time(long start, double duration) => Math.Clamp(Stopwatch.GetElapsedTime(start).TotalMilliseconds / duration, 0, 1);
    private static double Ease(long start, double duration) => MotionClock.Standard.Ease(Time(start, duration));
    private static double Mix(double from, double to, double t) => from + (to - from) * t;
    private void PaintEntrance(double t)
    {
        Opacity = t;
        var scale = .96 + .04 * t;
        RenderTransform = _reduce || t == 1 ? null : new ScaleTransform(scale, scale);
    }

    private void Tick()
    {
        bool running = false;
        if (_entrance != 0)
        {
            var t = Time(_entrance, 180);
            PaintEntrance(t >= 1 ? 1 : MotionClock.Standard.Ease(t));
            if (t >= 1) _entrance = 0;
            else running = true;
        }
        bool planExited = false;
        foreach (var item in _items.ToArray())
        {
            if (item.Progress != item.Target || item.Target == 0)
            {
                var t = Time(item.Start, 180);
                item.Progress = t >= 1 ? item.Target : Mix(item.From, item.Target, t);
                item.Visual.Opacity = item.Progress;
                double scale = _reduce ? 1 : .96 + .04 * item.Progress;
                item.Visual.RenderTransform = new ScaleTransform(scale, scale);
                if (item.Progress == 0 && item.Target == 0)
                {
                    planExited |= item.Slot != null;
                    Children.Remove(item.Visual); _items.Remove(item); _arrangeChanged = true;
                    continue;
                }
                running |= t < 1;
            }
            running |= item.Shift != 0 && Time(item.Shift, 180) < 1;
        }
        if (planExited && _pendingPlans is { } plans)
        {
            Update(_family!, plans, _reduce);
            running = true;
        }
        if (_items.Count == 0 && _waiting is { } next)
        {
            _waiting = null;
            Update(_family!, next, _reduce);
            running |= next.Length != 0;
        }
        if (_scroll != 0)
        {
            _offset = Mix(_origin, _to, Ease(_scroll, 350));
            if (Time(_scroll, 350) >= 1) _scroll = 0; else running = true;
        }
        if (_edgeTime != 0)
        {
            var t = Ease(_edgeTime, 200);
            _edgeLeft = Mix(_leftFrom, _leftTo, t); _edgeRight = Mix(_rightFrom, _rightTo, t);
            ApplyMask();
            if (Time(_edgeTime, 200) >= 1) _edgeTime = 0; else running = true;
        }
        if (!running) _clock.Stop();
        InvalidateMeasure();
        InvalidateArrange();
        if (Children.Count == 0) { IsVisible = false; SetLift(0, 0); }
    }

    private void ApplyMask()
    {
        static Color Ink(double fade) => Color.FromArgb((byte)Math.Clamp(Math.Round(255 * (1 - fade)), 0, 255), 0, 0, 0);
        double edge = Math.Min(.5, 40 / Math.Max(1, Bounds.Width));
        OpacityMask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = [new(Ink(_edgeLeft), 0), new(Colors.Black, edge), new(Colors.Black, 1 - edge), new(Ink(_edgeRight), 1)]
        };
    }

    internal void ResetLift() => SetLift(0, 0);

    private void SetLift(double lift, double inset)
    {
        if (Lift == lift && Inset == inset) return;
        Lift = lift; Inset = inset;
        LiftChanged?.Invoke();
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = Math.Min(832, available.Width);
        double content = Math.Max(1, width - 24);
        foreach (var child in Children) child.Measure(new Size(content, double.PositiveInfinity));
        var interaction = Interaction;
        double h = interaction?.DesiredSize.Height ?? 0;
        double f = _items.Count == 0 ? 0 : _items.Max(i => _reduce ? i.Target : i.Progress);
        if (!_reduce) f *= Opacity;
        double lift = Math.Max(h, 48 * f);
        double inset = Math.Max(h + 8 * (interaction?.Spatial ?? 0), 56 * f);
        SetLift(lift, inset);
        // Leave room for the retained 48px paint during exit. Layout insets are animated separately.
        return new Size(width, 16 + Math.Max(_items.Count > 0 ? 48 : 0, interaction?.FullHeight ?? 0));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var editor = Interaction;
        var width = _items.Sum(i => i.Visual.DesiredSize.Width) + (editor?.DesiredSize.Width ?? 0) + Math.Max(0, Children.Count - 1) * 8;
        _limit = Math.Max(0, width + 24 - final.Width);
        bool expanded = editor?.Child is InteractionCardPanel { Expanded: true };
        if (_expanded != expanded)
        {
            _expanded = expanded;
            if (_expanded) RevealEditor();
            _arrangeChanged = true;
        }
        var track = Math.Max(12, (final.Width - width) / 2);
        // Preserve the first visible surviving capsule while the scrollable
        // extent changes. The position tween below uses the last painted x, so
        // shrinking the extent cannot snap the items to the new scroll limit.
        if (_arrangeChanged && _offset > 0 && !_drag && !expanded && _scroll == 0 && _waiting == null)
        {
            double anchor = track + (editor == null ? 0 : editor.DesiredSize.Width + 8);
            foreach (var item in _items)
            {
                if (item.Target > 0 && item.Left + item.PaintedWidth > 12 && item.Left < final.Width - 12)
                {
                    _offset = anchor - item.Left;
                    break;
                }
                anchor += item.Visual.DesiredSize.Width + 8;
            }
        }
        _offset = Math.Clamp(_offset, 0, _limit);
        var x = track - _offset;
        void Place(Control visual, double left)
        {
            var size = visual.DesiredSize;
            visual.Arrange(new Rect(left, final.Height - 8 - size.Height, size.Width, size.Height));
        }
        if (editor != null) { Place(editor, x); x += editor.DesiredSize.Width + 8; }
        foreach (var item in _items)
        {
            if (_drag || _reduce || _expanded || _scroll != 0) item.Shift = 0;
            else if (_arrangeChanged && !double.IsNaN(item.Left) && Math.Abs(item.Left - x) > .5)
            {
                item.Delta = item.Left - x;
                item.Shift = Stopwatch.GetTimestamp();
                _clock.Start();
            }
            double delta = item.Shift == 0 ? 0 : item.Delta * Math.Pow(1 - Time(item.Shift, 180), 3);
            item.Left = x + delta;
            item.PaintedWidth = item.Visual.DesiredSize.Width;
            Place(item.Visual, item.Left);
            item.Visual.Clip = expanded ? new RectangleGeometry(new Rect(12 - item.Left, 0, Math.Max(0, final.Width - 24), 48)) : null;
            x += item.Visual.DesiredSize.Width + 8;
        }
        _arrangeChanged = false;
        double left = !expanded && _offset > 2 ? 1 : 0, right = !expanded && _limit - _offset > 2 ? 1 : 0;
        if (_leftTo != left || _rightTo != right)
        {
            _leftFrom = _edgeLeft; _rightFrom = _edgeRight; _leftTo = left; _rightTo = right;
            _edgeTime = Stopwatch.GetTimestamp(); _clock.Start();
        }
        return final;
    }

    internal void RevealEditor()
    {
        _origin = _offset; _to = 0;
        if (_reduce) { _offset = 0; InvalidateArrange(); }
        else { _scroll = Stopwatch.GetTimestamp(); _clock.Start(); }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_limit > 0 && !_expanded && !e.Handled)
        {
            _scroll = 0;
            foreach (var item in _items) item.Shift = 0;
            _offset = Math.Clamp(_offset - (Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y) * 56, 0, _limit);
            InvalidateArrange(); e.Handled = true;
        }
        base.OnPointerWheelChanged(e);
    }

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (_limit <= 0 || _expanded || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _press = e.GetPosition(this); _pressedOffset = _offset; _drag = false;
    }
    private void Moved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } start || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        double dx = e.GetPosition(this).X - start.X;
        if (!_drag && Math.Abs(dx) < 5) return;
        _drag = true; _scroll = 0; e.Pointer.Capture(this);
        _offset = Math.Clamp(_pressedOffset - dx, 0, _limit); InvalidateArrange(); e.Handled = true;
    }
    private void Released(object? sender, PointerReleasedEventArgs e)
    {
        _press = null;
        if (!_drag) return;
        e.Pointer.Capture(null); _drag = false; e.Handled = true;
    }
}
