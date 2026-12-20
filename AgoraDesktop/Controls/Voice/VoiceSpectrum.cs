using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal enum VoicePhase { Listening, Speaking, Thinking, Transcribing, Muted }

// VoiceSpectrumCapsule in VoiceChatBar.kt. Audio callbacks publish only band
// levels. The view owns interpolation and never retains a capture buffer.
internal sealed class VoiceSpectrum : Control
{
    private const int Count = 7;
    private static readonly StyledProperty<IBrush?> InkProperty =
        AvaloniaProperty.Register<VoiceSpectrum, IBrush?>("Ink");
    private readonly FrameTimer _clock;
    private readonly List<Visual> _tree = [];
    private readonly SolidColorBrush _brush = new();
    private readonly Avalonia.Animation.Easings.SplineEasing _ease = MotionClock.Standard;
    private readonly double[] _levels = new double[Count], _from = new double[Count], _target = new double[Count];
    private readonly double[] _measured = new double[Count];
    private readonly object _gate = new();
    private Color _oldInk, _ink;
    private long _phaseStart, _colorStart, _levelStart, _audioStamp;
    private bool _reduced, _hasAudio;
    private VoicePhase _phase;
    private IDisposable? _binding;
    private int _posted;

    public VoiceSpectrum()
    {
        Width = 72;
        Height = 26;
        IsHitTestVisible = false;
        _clock = new FrameTimer(this, Advance);
        AttachedToVisualTree += (_, _) =>
        {
            for (Visual? v = this; v != null; v = v.GetVisualParent())
            {
                _tree.Add(v);
                v.PropertyChanged += VisibilityChanged;
            }
            Advance();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            foreach (var v in _tree) v.PropertyChanged -= VisibilityChanged;
            _tree.Clear();
            _clock.Stop();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == InkProperty) Advance();
        };
        ShowPhase(VoicePhase.Listening, false);
    }

    internal bool IsClockRunning => _clock.IsEnabled;
    internal ReadOnlySpan<double> Levels => _levels;
    internal Color BarColor => _brush.Color;

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) Advance();
    }

    public void ShowPhase(VoicePhase phase, bool reduced)
    {
        if (_binding != null && _phase == phase && _reduced == reduced) return;
        if (_phase != phase)
        {
            lock (_gate)
            {
                Array.Clear(_measured);
                _hasAudio = false;
                _phase = phase;
            }
            _phaseStart = Environment.TickCount64;
            // A status wave is synthetic. Do not replay audio from the previous
            // turn when switching back to microphone or playback samples.
            _levels.CopyTo(_from, 0);
            Array.Clear(_target);
            _levelStart = _phaseStart;
        }
        _reduced = reduced;
        var (role, label) = phase switch
        {
            VoicePhase.Muted => ("Muted", "Microphone muted"),
            VoicePhase.Transcribing => ("Secondary", "Transcribing…"),
            VoicePhase.Speaking => ("Tertiary", "Assistant speaking"),
            VoicePhase.Thinking => ("Primary", "Thinking"),
            _ => ("Primary", "Listening")
        };
        AutomationProperties.SetName(this, UiText.Get(label));
        _binding?.Dispose();
        _binding = this.Bind(InkProperty, this.GetResourceObservable(role));
        Advance();
    }

    public void Push(ReadOnlySpan<byte> pcm, int sampleRate, bool playback)
    {
        lock (_gate)
        {
            // Gate both audio sources under the same lock as the visible phase.
            if (_phase != (playback ? VoicePhase.Speaking : VoicePhase.Listening)) return;
            Analyze(pcm, sampleRate, _measured);
            _audioStamp = Environment.TickCount64;
            _hasAudio = true;
        }
        if (Interlocked.Exchange(ref _posted, 1) == 0)
            Dispatcher.UIThread.Post(() => { Interlocked.Exchange(ref _posted, 0); Advance(); });
    }

    private void Advance()
    {
        if (_tree.Count == 0 || _tree.Exists(v => !v.IsVisible || v is Window { WindowState: WindowState.Minimized }))
        {
            _clock.Stop();
            return;
        }
        long now = Environment.TickCount64;
        var color = (GetValue(InkProperty) as ISolidColorBrush)?.Color ?? Colors.Transparent;
        if (_phase == VoicePhase.Muted) color = Color.FromArgb(107, color.R, color.G, color.B);
        if (_ink != color)
        {
            _oldInk = _brush.Color.A == 0 ? color : _brush.Color;
            _ink = color;
            _colorStart = now;
        }
        double mix = _reduced ? 1 : _ease.Ease(Math.Clamp((now - _colorStart) / 240d, 0, 1));
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * mix);
        _brush.Color = Color.FromArgb(Channel(_oldInk.A, _ink.A), Channel(_oldInk.R, _ink.R),
            Channel(_oldInk.G, _ink.G), Channel(_oldInk.B, _ink.B));
        bool animate = _brush.Color != _ink;
        if (_phase is VoicePhase.Thinking or VoicePhase.Transcribing)
        {
            double cycle = _phase == VoicePhase.Thinking ? 1200 : 900;
            double t = _reduced ? .5 : (now - _phaseStart) % cycle / cycle;
            for (int i = 0; i < Count; i++)
            {
                double peak = Math.Max(0, 1 - Math.Abs(i - (t * (Count + 3) - 2)) / 2);
                _levels[i] = _phase == VoicePhase.Thinking
                    ? .32 + .18 * Math.Sin(t * Math.Tau - i * .65) : .16 + .76 * peak * peak;
            }
            animate |= !_reduced;
        }
        else
        {
            // Sample the previous transition before retargeting. Capture can
            // publish more frequently than the desktop refreshes.
            double t = _reduced ? 1 : Math.Clamp((now - _levelStart) / 75d, 0, 1);
            for (int i = 0; i < Count; i++) _levels[i] = _from[i] + (_target[i] - _from[i]) * t;
            lock (_gate)
            {
                while (_hasAudio && now - _audioStamp >= 100)
                {
                    // No packets between spoken turns. Relax at a fixed rate, independent of refresh.
                    _audioStamp += 32;
                    Decay(_measured);
                    _hasAudio = _measured.AsSpan().IndexOfAnyExcept(0d) >= 0;
                }
                if (!_measured.AsSpan().SequenceEqual(_target))
                {
                    _levels.CopyTo(_from, 0);
                    _measured.CopyTo(_target, 0);
                    _levelStart = now;
                    if (_reduced) _measured.CopyTo(_levels, 0);
                    else animate = true;
                }
                animate |= _hasAudio;
            }
            animate |= t < 1;
        }
        if (animate) _clock.Start();
        else _clock.Stop();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        for (int i = 0; i < Count; i++)
        {
            double height = 4 + (Bounds.Height - 4) * _levels[i];
            double x = i * (Bounds.Width - 4) / (Count - 1);
            context.DrawRectangle(_brush, null, new Rect(x, (Bounds.Height - height) / 2, 4, height), 2, 2);
        }
    }

    private static void Decay(Span<double> values)
    {
        foreach (ref double value in values)
        {
            value *= .72;
            if (value < .01) value = 0;
        }
    }

    // VoiceSpectrumAnalyzer.kt: latest 128 mono PCM16LE samples, Hann window,
    // seven logarithmic bands from 120 to 3800 Hz, arranged from the center out.
    private const int Size = 128;
    private static readonly double[] Hann = new double[Size];
    private static readonly Complex[] Twiddles = new Complex[Size / 2];
    private static readonly double[] Edges = new double[Count + 1];

    static VoiceSpectrum()
    {
        for (int i = 0; i < Size; i++) Hann[i] = .5 - .5 * Math.Cos(Math.Tau * i / Size);
        for (int i = 0; i < Size / 2; i++) Twiddles[i] = Complex.FromPolarCoordinates(1, -Math.Tau * i / Size);
        for (int i = 0; i <= Count; i++) Edges[i] = 120 * Math.Pow(3800d / 120, i / (double)Count);
    }

    internal static void Analyze(ReadOnlySpan<byte> pcm, int sampleRate, Span<double> levels)
    {
        if (pcm.Length < 2 || sampleRate <= 0) { Decay(levels); return; }
        int samples = pcm.Length / 2;
        Span<Complex> fft = stackalloc Complex[Size];
        fft.Clear();
        int first = Math.Max(0, Size - samples);
        for (int i = first; i < Size; i++)
        {
            int index = (samples - Size + i) * 2;
            fft[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[index..]) * Hann[i] / 32768;
        }
        for (int i = 1, j = 0; i < Size; i++)
        {
            int bit = Size / 2;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (fft[i], fft[j]) = (fft[j], fft[i]);
        }
        for (int length = 2; length <= Size; length *= 2)
            for (int offset = 0; offset < Size; offset += length)
                for (int k = 0; k < length / 2; k++)
                {
                    int a = offset + k, b = a + length / 2;
                    var v = fft[b] * Twiddles[k * Size / length];
                    (fft[a], fft[b]) = (fft[a] + v, fft[a] - v);
                }
        ReadOnlySpan<int> order = [5, 3, 1, 0, 2, 4, 6];
        for (int i = 0; i < Count; i++)
        {
            int band = order[i];
            int start = Math.Clamp((int)(Edges[band] * Size / sampleRate), 1, Size / 2 - 1);
            int end = Math.Clamp((int)(Edges[band + 1] * Size / sampleRate), start + 1, Size / 2);
            double energy = 0;
            foreach (var bin in fft[start..end]) energy += bin.Real * bin.Real + bin.Imaginary * bin.Imaginary;
            double rms = Math.Sqrt(energy / (end - start)) / (Size / 2);
            double target = Math.Clamp((20 * Math.Log10(Math.Max(rms, 1e-6)) + 54) / 42, 0, 1);
            levels[i] += (target - levels[i]) * (target > levels[i] ? .58 : .24);
        }
    }
}
