using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop;

/// <summary>Vertical wheel motion shared by settings, chat, drawer and their overlay bars.</summary>
public static class SmoothScroll
{
    // Rendrop's QScrollArea uses a 20-unit singleStep and the user's wheel line count.
    private const double SingleStep = 20, WheelTau = .045, SectionTau = .090, Land = .5;
    private const uint GetWheelScrollLines = 0x0068;
    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint action, uint param, out uint lines, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct InputSource { public uint DeviceType, Origin; }
    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out InputSource source);

    private static readonly ConditionalWeakTable<ScrollViewer, State> States = new();

    public static void Attach(ScrollViewer viewer, Func<bool>? reduced = null)
    {
        var state = States.GetValue(viewer, static v => new State(v));
        state.Reduced = reduced;
        if (state.Attached) return;
        state.Attached = true;
        viewer.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (Maximum(viewer) <= 0 || !OwnsVerticalWheel(viewer, e) || Native(e))
            {
                state.Stop();
                return;
            }
            state.Wheel(e.Delta.Y);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        viewer.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Mouse || e.Source is Visual source &&
                source.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>() is not null) state.Stop();
        }, RoutingStrategies.Tunnel, true);
        viewer.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Home or Key.End or Key.Space)
                state.Stop();
        }, RoutingStrategies.Tunnel, true);
    }

    // ScrollContentPresenter may not have materialized nested lists when the
    // dialog opens. Resolve the actual viewport from the live route on each tick.
    internal static void DialogWheel(Control dialog, PointerWheelEventArgs e, Func<bool> reduced)
    {
        if (e.Handled || e.Delta.Y == 0 || Native(e)) return;
        for (var node = e.Source as Visual; node != null && node != dialog; node = node.GetVisualParent())
        {
            if (node is not ScrollViewer viewer || Maximum(viewer) <= 0 ||
                viewer.VerticalScrollBarVisibility == Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled) continue;
            Attach(viewer, reduced);
            NudgeWheel(viewer, e.Delta, reduced);
            e.Handled = true;
            return;
        }
    }

    internal static bool OwnsVerticalWheel(ScrollViewer viewer, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y)) return false;
        // A tunnelling parent receives the event before a nested editor or code block.
        for (var node = e.Source as Visual; node is not null && node != viewer; node = node.GetVisualParent())
            if (node is ScrollViewer inner && Maximum(inner) > 0 &&
                inner.VerticalScrollBarVisibility != Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled) return false;
        return true;
    }

    private static bool Native(PointerWheelEventArgs e)
    {
        if ((e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt)) != 0 ||
            e.Pointer.Type != PointerType.Mouse || e.Delta.X != 0) return true;
        // Avalonia's routed event has no pixelDelta/phase. Prefer the Windows device
        // tag and treat fractional deltas as precise when a driver omits that tag.
        return Math.Abs(e.Delta.Y - Math.Round(e.Delta.Y)) > .0001 ||
            OperatingSystem.IsWindowsVersionAtLeast(6, 2) && GetCurrentInputMessageSource(out var source) && source.DeviceType == 8;
    }

    private static double Maximum(ScrollViewer viewer) => Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);

    public static void Stop(ScrollViewer viewer)
    {
        if (States.TryGetValue(viewer, out var state)) state.Stop();
    }

    // A change to the measured content above the reader moves both ends of
    // a wheel animation. Ordinary external offset writes still cancel motion.
    internal static void Rebase(ScrollViewer viewer, double y)
    {
        if (States.TryGetValue(viewer, out var state)) state.Rebase(y);
        else viewer.Offset = new Vector(viewer.Offset.X, y);
    }

    public static void ScrollTo(ScrollViewer viewer, double y) =>
        States.GetValue(viewer, static v => new State(v)).Chase(y, SectionTau);

    public static void NudgeWheel(ScrollViewer viewer, Vector delta, Func<bool>? reduced = null)
    {
        var state = States.GetValue(viewer, static v => new State(v));
        if (reduced is not null) state.Reduced = reduced;
        state.Wheel(delta.Y);
    }

    internal static void OverlayWheel(ScrollViewer viewer, PointerWheelEventArgs e, Func<bool>? reduced)
    {
        if (!Native(e)) { NudgeWheel(viewer, e.Delta, reduced); return; }
        Stop(viewer);
        // The overlay sits alongside the viewport, so native wheel handling must be forwarded.
        if (TopLevel.GetTopLevel(viewer) is not { } root) return;
        var target = viewer.Presenter as Control ?? viewer;
        target.RaiseEvent(new PointerWheelEventArgs(target, e.Pointer, root,
            e.GetPosition(root), e.Timestamp, e.Properties, e.KeyModifiers, e.Delta));
    }

    private sealed class State
    {
        private readonly ScrollViewer viewer;
        private readonly FrameTimer clock;
        private double target, position, tau;
        private long previous;
        private bool writing;
        public bool Attached;
        public Func<bool>? Reduced;

        public State(ScrollViewer viewer)
        {
            this.viewer = viewer;
            clock = new FrameTimer(viewer, Tick);
            viewer.DetachedFromVisualTree += (_, _) => Stop();
            viewer.PropertyChanged += (_, change) =>
            {
                if (!clock.IsEnabled) return;
                if (change.Property == ScrollViewer.OffsetProperty && !writing) Stop();
                if (change.Property == ScrollViewer.ExtentProperty || change.Property == ScrollViewer.ViewportProperty)
                {
                    double max = Maximum(viewer);
                    target = Math.Clamp(target, 0, max);
                    position = Math.Clamp(position, 0, max);
                }
            };
        }

        public void Stop() => clock.Stop();

        public void Rebase(double y)
        {
            double before = viewer.Offset.Y;
            Write(y);
            if (!clock.IsEnabled) return;
            position = viewer.Offset.Y;
            target = Math.Clamp(target + (position - before), 0, Maximum(viewer));
        }

        public void Wheel(double delta)
        {
            if (delta == 0 || Maximum(viewer) <= 0) { Stop(); return; }
            uint lines = OperatingSystem.IsWindows() && SystemParametersInfoW(GetWheelScrollLines, 0, out uint count, 0)
                ? count : 3u;
            double step = lines == uint.MaxValue ? viewer.Viewport.Height : lines * SingleStep;
            Chase((clock.IsEnabled ? target : viewer.Offset.Y) - delta * step, WheelTau);
        }

        public void Chase(double value, double duration)
        {
            tau = duration;
            target = Math.Clamp(value, 0, Maximum(viewer));
            if (!clock.IsEnabled) position = viewer.Offset.Y;
            if (Reduced?.Invoke() == true || Math.Abs(target - position) < Land)
            {
                Stop(); Write(target); return;
            }
            if (clock.IsEnabled) return;
            previous = Stopwatch.GetTimestamp();
            clock.Start();
        }

        private void Write(double value)
        {
            writing = true;
            try { viewer.Offset = new Vector(viewer.Offset.X, value); }
            finally { writing = false; }
        }

        private void Tick()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(previous, now).TotalSeconds;
            previous = now;
            position = target + (position - target) * Math.Exp(-elapsed / tau);
            if (Reduced?.Invoke() == true || Math.Abs(target - position) < Land) { position = target; Stop(); }
            Write(position);
        }
    }
}
