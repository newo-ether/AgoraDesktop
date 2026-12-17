using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// One controller per group. Layout stays in the saved order until release, while transforms
// track the proposed slots. This keeps capture, focus and scroll position on the original rows.
internal sealed class ProviderReorder
{
    private sealed class Item(string name, Button row)
    {
        public readonly string Name = name;
        public readonly Button Row = row;
        public readonly MatrixTransform Transform = new();
        public double Offset, Velocity, Target;
        public double Lift, FromTop, FromBottom, FromLift, TargetTop, TargetBottom, TargetLift;
        public long Changed;
        public bool PreviousClip;
        public Border? Surface;
    }

    private readonly List<Item> items = [];
    private readonly ScrollViewer viewport;
    private readonly Action<IReadOnlyList<string>> save;
    private readonly Action<string> notice;
    private readonly Func<bool> reduceMotion;
    private readonly FrameTimer clock;
    private readonly Avalonia.Animation.Easings.SplineEasing ease = MotionClock.Standard;
    private Item? pressed, dragging;
    private IPointer? pointer;
    private int origin, target;
    private double start, cursor, scrollAtPress;
    private long last;
    private bool reduced;

    public ProviderReorder(ScrollViewer viewport, Func<bool> reduceMotion, Action<IReadOnlyList<string>> save, Action<string> notice)
    {
        this.viewport = viewport;
        this.reduceMotion = reduceMotion;
        this.save = save;
        this.notice = notice;
        clock = new FrameTimer(viewport, Tick);
    }

    public int IndexOf(Button row) => items.FindIndex(item => item.Row == row);

    public void Attach(string name, Button row, Button handle, Action<int> menu)
    {
        var item = new Item(name, row);
        items.Add(item);
        row.DetachedFromVisualTree += (_, _) =>
        {
            clock.Stop();
            pointer = null;
            dragging = pressed = null;
        };
        handle.Click += (_, e) => { e.Handled = true; menu(items.IndexOf(item)); };
        handle.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || items.Count < 2 || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(viewport).Y;
            scrollAtPress = viewport.Offset.Y;
            pressed = item;
            pointer = e.Pointer;
        }, RoutingStrategies.Tunnel);
        handle.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer != pointer || pressed != item) return;
            cursor = e.GetPosition(viewport).Y;
            if (dragging is null)
            {
                if (Math.Abs(cursor - start) < 5) return;
                SmoothScroll.Stop(viewport);
                reduced = reduceMotion();
                origin = target = items.IndexOf(item);
                dragging = item;
                start -= item.Offset;
                item.Row.ZIndex = 2;
                if (item.Surface is null) item.PreviousClip = row.ClipToBounds;
                item.Row.ClipToBounds = false;
                item.Surface = row.FindDescendantOfType<Border>();
                e.Pointer.Capture(handle);
                if (!clock.IsEnabled)
                {
                    last = Stopwatch.GetTimestamp();
                    clock.Start();
                }
            }
            Follow();
        }, RoutingStrategies.Tunnel, true);
        handle.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != pointer || pressed != item) return;
            pointer = null;
            pressed = null;
            if (dragging is null) return;
            e.Handled = true;
            cursor = e.GetPosition(viewport).Y;
            Follow();
            e.Pointer.Capture(null);
            Release(true);
        }, RoutingStrategies.Tunnel, true);
        handle.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer != pointer || pressed != item) return;
            pointer = null;
            pressed = null;
            if (dragging is not null) Release(false);
        };
    }

    private void Follow()
    {
        var held = dragging!;
        double delta = cursor - start + viewport.Offset.Y - scrollAtPress;
        double top = held.Row.Bounds.Top;
        held.Offset = Math.Clamp(delta, items[0].Row.Bounds.Top - top,
            items[^1].Row.Bounds.Bottom - held.Row.Bounds.Bottom);
        held.Velocity = 0;
        // Cross half of each neighboring slot. Heights vary with provider descriptions.
        target = origin;
        double offset = held.Offset;
        int direction = Math.Sign(offset);
        while (direction != 0 && target + direction >= 0 && target + direction < items.Count)
        {
            double step = items[target + direction].Row.Bounds.Height + 2;
            if (offset * direction < step / 2) break;
            target += direction;
            offset -= direction * step;
        }
        held.Target = held.Offset - offset;
        double distance = held.Row.Bounds.Height + 2;
        for (int i = 0; i < items.Count; i++)
        {
            int shift = i < origin && i >= target ? 1 : i > origin && i <= target ? -1 : 0;
            var item = items[i];
            if (item != held) item.Target = shift * distance;
            SetShape(item, i + shift == 0, item == held);
        }
        Paint(held);
    }

    private void Release(bool commit)
    {
        var held = dragging!;
        dragging = null;
        held.Row.ZIndex = 1;
        if (commit && target != origin && held.Row.Parent is StackPanel group)
        {
            var order = items.Select(item => item.Name).ToList();
            order.RemoveAt(origin);
            order.Insert(target, held.Name);
            try { save(order); }
            catch (Exception error) { notice(error.Message); commit = false; }
            if (commit)
            {
                // Rebase every in-flight translation against its new layout origin before repaint.
                foreach (var item in items) item.Offset -= item.Target;
                int first = group.Children.IndexOf(items[0].Row);
                items.RemoveAt(origin);
                items.Insert(target, held);
                group.Children.Move(first + origin, first + target);
                for (int i = 0; i < items.Count; i++)
                    items[i].Row.Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0);
            }
        }
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            item.Target = 0;
            SetShape(item, i == 0, false);
            Paint(item);
        }
    }

    private static void SetShape(Item item, bool first, bool lifted)
    {
        // The Add Provider footer always owns the outer bottom corners.
        double top = lifted || first ? 24 : 5, bottom = lifted ? 24 : 5, lift = lifted ? 1 : 0;
        if (item.TargetTop == top && item.TargetBottom == bottom && item.TargetLift == lift) return;
        if (lift != item.TargetLift)
            item.Row.SetCurrentValue(Button.BackgroundProperty, (IBrush)item.Row.FindResource(lifted ? "Tonal6" : "Tonal1")!);
        item.FromTop = item.Row.CornerRadius.TopLeft;
        item.FromBottom = item.Row.CornerRadius.BottomLeft;
        item.FromLift = item.Lift;
        item.TargetTop = top;
        item.TargetBottom = bottom;
        item.TargetLift = lift;
        if (item.FromTop == top && item.FromBottom == bottom && item.FromLift == lift)
        {
            item.Changed = 0;
            return;
        }
        item.Changed = Stopwatch.GetTimestamp();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
        last = now;
        if (dragging is not null)
        {
            double edge = Math.Clamp(cursor - (viewport.Viewport.Height - 48), 0, 48) + Math.Clamp(cursor - 112, -48, 0);
            if (edge != 0)
                viewport.Offset = new Vector(viewport.Offset.X, viewport.Offset.Y + edge * 12 * Math.Min(.04, dt));
            Follow();
        }
        bool active = dragging is not null;
        double decay = Math.Exp(-20 * dt);
        foreach (var item in items)
        {
            if (item.Changed == 0 && item.Velocity == 0 && item.Offset == item.Target) continue;
            if (item != dragging)
            {
                // Compose Spring.StiffnessMediumLow (400), critically damped. Carry velocity on reversal.
                double delta = item.Offset - item.Target;
                double v = item.Velocity + 20 * delta;
                item.Offset = item.Target + (delta + v * dt) * decay;
                item.Velocity = (item.Velocity - 20 * v * dt) * decay;
                if (reduced || (Math.Abs(item.Offset - item.Target) < .05 && Math.Abs(item.Velocity) < 1))
                {
                    item.Offset = item.Target;
                    item.Velocity = 0;
                }
                else active = true;
            }
            if (item.Changed != 0)
            {
                double t = reduced ? 1 : Math.Clamp(Stopwatch.GetElapsedTime(item.Changed, now).TotalMilliseconds / 200, 0, 1);
                double f = ease.Ease(t);
                double top = item.FromTop + (item.TargetTop - item.FromTop) * f;
                double bottom = item.FromBottom + (item.TargetBottom - item.FromBottom) * f;
                item.Lift = item.FromLift + (item.TargetLift - item.FromLift) * f;
                item.Row.CornerRadius = new CornerRadius(top, top, bottom, bottom);
                if (item.Surface is { } surface)
                    surface.BoxShadow = item.Lift <= 0 ? default : new BoxShadows(new BoxShadow
                    {
                        OffsetY = 3 * item.Lift, Blur = 9 * item.Lift, Color = Color.FromArgb((byte)(64 * item.Lift), 0, 0, 0)
                    });
                if (t >= 1) item.Changed = 0;
                else active = true;
            }
            Paint(item);
        }
        if (!active)
        {
            clock.Stop();
            foreach (var item in items)
            {
                item.Row.RenderTransform = null;
                item.Row.ZIndex = 0;
                if (item.Surface is not null)
                {
                    item.Row.ClipToBounds = item.PreviousClip;
                    item.Surface = null;
                }
            }
        }
    }

    private static void Paint(Item item)
    {
        if (item.Row.RenderTransform is null && item.Offset == 0 && item.Lift == 0) return;
        double scale = 1 + .02 * item.Lift;
        item.Transform.Matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(0, item.Offset);
        item.Row.RenderTransform = item.Transform;
    }
}
