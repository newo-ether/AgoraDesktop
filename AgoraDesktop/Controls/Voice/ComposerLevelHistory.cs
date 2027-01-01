using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

/// <summary>
/// Scrolling loudness history drawn inside the composer voice capsule, ported from
/// ComposerLevelHistory.kt. Bars sit by absolute sample number on the producer's 70 ms clock, so
/// only frame time moves them; both ends fade out; while transcribing, the scroll freezes under a
/// soft highlight that sweeps across the bars.
/// </summary>
public sealed class ComposerLevelHistory : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<ComposerLevelHistory>();
    public static readonly StyledProperty<double> AlphaProperty =
        AvaloniaProperty.Register<ComposerLevelHistory, double>(nameof(Alpha), 1);

    private const double BarWidth = 3;
    private const double Step = 5;
    private const double HeadLag = 2;
    private const double SweepMilliseconds = 1100;
    private const double SweepStrengthMilliseconds = 240;
    private const double EdgeFade = 16;

    // Keep enough history to widen the composer mid-recording, including the
    // two pending samples and the partial bar at the left edge.
    internal static int CapacityFor(double width) => (int)Math.Ceiling(width / Step + HeadLag) + 1;

    private SpeechLevelRecorder? recorder;
    private bool transcribing;
    private bool attached;
    private FrameTimer? frame;
    private double head;
    private double sweepStrength, strengthFrom, strengthTo, strengthStartMs;
    private bool sweepActive;
    private double sweepStartMs, sweep;

    public ComposerLevelHistory()
    {
        Height = 24;
        IsHitTestVisible = false;
        AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            if (recorder != null) recorder.RunningChanged += RecordingChanged;
            RecordingChanged();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (recorder != null) recorder.RunningChanged -= RecordingChanged;
            attached = false;
            frame?.Stop();
        };
    }

    static ComposerLevelHistory() => AffectsRender<ComposerLevelHistory>(ForegroundProperty, AlphaProperty);

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public double Alpha { get => GetValue(AlphaProperty); set => SetValue(AlphaProperty, value); }

    public SpeechLevelRecorder? Recorder
    {
        get => recorder;
        set
        {
            if (attached && recorder != null) recorder.RunningChanged -= RecordingChanged;
            recorder = value;
            if (attached && recorder != null) recorder.RunningChanged += RecordingChanged;
            RecordingChanged();
        }
    }

    public bool Transcribing
    {
        get => transcribing;
        set
        {
            if (transcribing == value) return;
            transcribing = value;
            double now = NowMilliseconds();
            strengthFrom = sweepStrength;
            strengthTo = value ? 1 : 0;
            strengthStartMs = now;
            SyncClock();
        }
    }

    private static double NowMilliseconds() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    private bool ShouldRun() => attached && recorder is not null &&
        (recorder.IsRunning || transcribing || sweepStrength != strengthTo || sweepActive);

    // Device startup is asynchronous. Begin advancing when capture actually starts,
    // even if the recording capsule has already finished its entrance.
    private void RecordingChanged()
    {
        if (recorder?.IsRunning == true || recorder?.StartedAt is null or 0)
        {
            head = -HeadLag;
            sweepStrength = strengthFrom = strengthTo = sweep = 0;
            sweepActive = transcribing = false;
        }
        SyncClock();
        InvalidateVisual();
    }

    private void SyncClock()
    {
        bool run = ShouldRun();
        if (!run) { frame?.Stop(); return; }
        if (frame is null) frame = new FrameTimer(this, Tick);
        frame.Start();
    }

    private void Tick()
    {
        long nowTimestamp = Stopwatch.GetTimestamp();
        double nowMs = nowTimestamp * 1000.0 / Stopwatch.Frequency;
        if (recorder is { IsRunning: true } source && !transcribing)
        {
            long start = source.StartedAt;
            if (start != 0)
                head = (nowTimestamp - start) * 1000.0 / Stopwatch.Frequency / SpeechLevelRecorder.TickMilliseconds - HeadLag;
        }
        if (sweepStrength != strengthTo)
        {
            double t = Math.Clamp((nowMs - strengthStartMs) / SweepStrengthMilliseconds, 0, 1);
            sweepStrength = strengthFrom + (strengthTo - strengthFrom) * MotionClock.Standard.Ease(t);
            if (t >= 1) sweepStrength = strengthTo;
        }
        bool active = transcribing || sweepStrength > 0;
        if (active && !sweepActive) sweepStartMs = nowMs;
        sweepActive = active;
        if (sweepActive) sweep = ((nowMs - sweepStartMs) % SweepMilliseconds) / SweepMilliseconds;
        InvalidateVisual();
        if (!ShouldRun()) frame?.Stop();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, height = Bounds.Height;
        if (recorder is null || width <= 0 || height <= 0 || Alpha <= 0.001) return;
        var (samples, total, start) = recorder.Snapshot();
        if (start == 0) return;
        var color = (Foreground as ISolidColorBrush)?.Color ?? Colors.Black;
        double strength = sweepStrength;
        float sweepCenter = sweepActive ? (float)(-0.25 + 1.5 * sweep) : 0f;
        var rect = new Rect(0, 0, width, height);
        double fade = Math.Min(EdgeFade / width, 0.5);
        var mask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                new GradientStop(Color.FromArgb(255, 0, 0, 0), fade),
                new GradientStop(Color.FromArgb(255, 0, 0, 0), 1 - fade),
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 1),
            }
        };
        using (context.PushOpacity(Alpha))
        using (context.PushClip(rect))
        using (context.PushOpacityMask(mask, rect))
        {
            // Fill unsampled time with the silence baseline. Keep the same
            // scroll speed and spacing as the window changes size.
            int slots = CapacityFor(width);
            double position = Math.Min(head, total);
            for (int offset = 0; offset < slots; offset++)
            {
                // Sample n is due at tick n and enters at the right edge at head n - 1.
                int n = total - offset;
                double x = width - Step * (position - n + 1);
                if (x >= width) continue;
                if (x + BarWidth < 0) break;
                float level = offset < samples.Length ? samples[^(offset + 1)] : 0;
                double u = (x + BarWidth / 2) / width;
                double glow = 0;
                if (strength > 0)
                {
                    double distance = (u - sweepCenter) / 0.14;
                    glow = strength * Math.Exp(-distance * distance);
                }
                double barAlpha = Math.Clamp(0.9 - strength * 0.5 + glow * 0.55, 0, 1);
                double barHeight = Math.Min(height, Math.Max(BarWidth, level * height * (1 + glow * 0.2)));
                var brush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(color, barAlpha);
                context.DrawRectangle(brush, null,
                    new Rect(x, (height - barHeight) / 2, BarWidth, barHeight), BarWidth / 2, BarWidth / 2);
            }
        }
    }
}
