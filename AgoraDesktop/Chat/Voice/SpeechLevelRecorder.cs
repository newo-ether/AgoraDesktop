using System;
using System.Collections.Generic;
using System.Diagnostics;
using Agora.Execution;
using Avalonia.Threading;

namespace AgoraDesktop;

/// <summary>
/// Loudness history behind the composer voice capsule, a port of SpeechInputController: one
/// peak sample per 70 ms tick on an absolute schedule from the capture start.
/// The capture thread only raises the pending peak; ticks run on the UI thread.
/// </summary>
public sealed class SpeechLevelRecorder
{
    public const int TickMilliseconds = 70;
    private readonly int capacity;

    private readonly object gate = new();
    private readonly List<float> samples = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(TickMilliseconds) };
    private float peak;
    private long start;
    private long elapsedMilliseconds;
    private int tick, total;
    private bool running;

    public SpeechLevelRecorder() : this(96) { }

    internal SpeechLevelRecorder(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
        timer.Tick += OnTick;
    }

    /// <summary>Raised on the UI thread after each sample tick, so elapsed text can follow it.</summary>
    public event Action? Advanced;
    internal event Action? RunningChanged;

    public bool IsRunning
    {
        get { lock (gate) return running; }
    }

    public long ElapsedMilliseconds
    {
        get { lock (gate) return elapsedMilliseconds; }
    }

    internal long StartedAt { get { lock (gate) return start; } }

    public (float[] Samples, int Total, long Start) Snapshot()
    {
        lock (gate) return (samples.ToArray(), total, start);
    }

    // One capture frame already reduced to 0..1 dBFS loudness, same mapping as pcmFrameLevel.
    public static double FrameLevel(ReadOnlySpan<byte> pcm) =>
        Math.Clamp((VoiceAudio.Level(pcm) + 60) / 60, 0, 1);

    public void AddPeak(double level)
    {
        lock (gate)
        {
            if (!running) return;
            float value = (float)Math.Clamp(level, 0, 1);
            if (value > peak) peak = value;
        }
    }

    public void Start()
    {
        lock (gate)
        {
            samples.Clear();
            peak = 0; tick = 0; total = 0; elapsedMilliseconds = 0;
            start = Stopwatch.GetTimestamp();
            running = true;
        }
        Schedule();
        RunningChanged?.Invoke();
    }

    public void Stop()
    {
        lock (gate) running = false;
        timer.Stop();
        RunningChanged?.Invoke();
    }

    /// <summary>Drops the history and its clock once the capsule has collapsed.</summary>
    public void Reset()
    {
        lock (gate)
        {
            running = false;
            samples.Clear();
            peak = 0; tick = 0; total = 0; elapsedMilliseconds = 0; start = 0;
        }
        timer.Stop();
        RunningChanged?.Invoke();
    }

    private void Schedule()
    {
        double remaining;
        lock (gate)
        {
            if (!running) return;
            double now = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
            double due = start * 1000.0 / Stopwatch.Frequency + (tick + 1) * (double)TickMilliseconds;
            remaining = due - now;
        }
        // Absolute schedule: a late tick shortens the next wait instead of drifting.
        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
        timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        timer.Stop();
        long now = Stopwatch.GetTimestamp();
        bool alive;
        lock (gate)
        {
            alive = running;
            if (!alive) return;
            tick++;
            elapsedMilliseconds = (long)((now - start) * 1000.0 / Stopwatch.Frequency);
            samples.Add(peak);
            if (samples.Count > capacity) samples.RemoveAt(0);
            total = tick;
            peak = 0;
        }
        Advanced?.Invoke();
        if (alive) Schedule();
    }
}
