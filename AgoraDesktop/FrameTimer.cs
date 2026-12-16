using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

/// <summary>UI-thread animation callbacks, batched into one frame request per window.
/// Timelines measure their own elapsed time so a skipped frame never stretches an animation.</summary>
internal sealed class FrameTimer(Visual owner, Action tick)
{
    private static readonly ConditionalWeakTable<TopLevel, FramePump> Windows = new();
    private FramePump? pump;
    private DispatcherTimer? waiting;

    public bool IsEnabled => pump is not null || waiting is not null;

    public void Start()
    {
        if (IsEnabled) return;
        if (TopLevel.GetTopLevel(owner) is { } window) Join(window);
        else
        {
            // Entrances may start while a page is still being constructed. Join
            // its first rendered frame, even on a 144 Hz display.
            owner.AttachedToVisualTree += Attached;
            waiting = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) =>
            {
                // Complete finite fades even if the pending page was discarded.
                if (waiting is not null) tick();
            });
        }
    }

    private void Attached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (TopLevel.GetTopLevel(owner) is not { } window) return;
        Stop();
        Join(window);
    }

    private void Join(TopLevel window)
    {
        pump = Windows.GetValue(window, static top => new FramePump(top));
        pump.Add(this);
    }

    public void Stop()
    {
        if (waiting is not null) owner.AttachedToVisualTree -= Attached;
        waiting?.Stop();
        waiting = null;
        pump?.Remove(this);
        pump = null;
    }

    private void Advance() => tick();

    private sealed class FramePump
    {
        private readonly TopLevel window;
        private readonly HashSet<FrameTimer> active = new();
        private readonly List<FrameTimer> batch = new();
        private readonly DispatcherTimer watchdog = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        private readonly Action<TimeSpan> frame;
        private bool pending;
        private long last;

        public FramePump(TopLevel window)
        {
            this.window = window;
            frame = OnFrame;
            // Minimized windows may stop receiving frames. Finish transitions and their
            // completion callbacks even if the compositor is asleep.
            watchdog.Tick += (_, _) =>
            {
                if (Stopwatch.GetElapsedTime(last) >= watchdog.Interval) Advance();
            };
        }

        public void Add(FrameTimer timer)
        {
            if (!active.Add(timer) || active.Count != 1) return;
            last = Stopwatch.GetTimestamp();
            watchdog.Start();
            Request();
        }

        public void Remove(FrameTimer timer)
        {
            active.Remove(timer);
            if (active.Count == 0) watchdog.Stop();
        }

        private void Request()
        {
            if (pending || active.Count == 0) return;
            pending = true;
            window.RequestAnimationFrame(frame);
        }

        private void OnFrame(TimeSpan elapsed)
        {
            pending = false;
            Advance();
            Request();
        }

        private void Advance()
        {
            if (batch.Count != 0 || active.Count == 0) return;
            last = Stopwatch.GetTimestamp();
            // A tick may stop itself, switch pages, or start the next animation.
            batch.AddRange(active);
            try
            {
                foreach (var timer in batch)
                    if (timer.pump == this) timer.Advance();
            }
            finally { batch.Clear(); }
        }
    }
}
