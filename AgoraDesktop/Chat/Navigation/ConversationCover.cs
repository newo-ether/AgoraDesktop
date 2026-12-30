using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

// sync.js owns one identified cover barrier; a superseded request can never reveal a newer one.
// The reveal waits for Compose's CoveredLayoutStabilityTracker: the same non-null layout
// signature sampled three times at a 32 ms cadence, or an 8 s timeout.
public sealed class ConversationCover : Border
{
    private const double FadeMilliseconds = 200;
    private const double LayoutSampleIntervalMs = 32;
    private const double SettleTimeoutMs = 8000;
    private const int StableLayoutSamples = 3;
    private readonly FrameTimer _clock;
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly Grid _range = new();
    private readonly MaterialCircularProgress _spinner;
    private TaskCompletionSource<bool>? _step;
    private Action? _tick;
    private long _request;
    private string? _previousSignature;
    private int _stableSamples;
    private long _settleStarted, _lastSample;
    public bool Active { get; private set; }
    public string Phase { get; private set; } = "idle";
    public event Action? Changed;

    public ConversationCover(bool reduced)
    {
        Name = "ConversationCover"; IsVisible = false; Opacity = 0;
        this.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        _spinner = new MaterialCircularProgress(48, 5, reduced)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsPaused = true
        };
        _spinner.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        _range.Children.Add(_spinner); Child = _range;
        _clock = new FrameTimer(this, () => _tick?.Invoke());
        PointerPressed += (_, e) => e.Handled = true;
        PointerWheelChanged += (_, e) => e.Handled = true;
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    public void SetRange(double top, double bottom) => _range.Margin = new Thickness(0, top, 0, bottom);

    // The cover fades in, the mutation runs underneath, then sample decides when the page is
    // settled. sample may reposition the viewport and return null to restart the stability count;
    // a non-null signature is compared against the previous sample.
    public async Task RunAsync(Func<Task> mutation, Func<string?> sample)
    {
        long request = ++_request;
        CompleteStep(false);
        _spinner.IsPaused = false;
        Active = IsVisible = true; Phase = "covering"; Changed?.Invoke();
        if (!await FadeAsync(request, 1)) return;
        Exception? failure = null;
        try
        {
            Phase = "loading";
            await mutation();
        }
        catch (Exception error) { failure = error; }
        if (request != _request) return;
        Phase = "settling";
        if (!await SettleAsync(request, sample)) return;
        Phase = "revealing";
        if (!await FadeAsync(request, 0)) return;
        _spinner.IsPaused = true;
        Active = IsVisible = false; Phase = "idle"; Changed?.Invoke();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void Cancel()
    {
        ++_request; CompleteStep(false);
        _spinner.IsPaused = true;
        Active = IsVisible = false; Opacity = 0; Phase = "idle"; Changed?.Invoke();
    }

    private Task<bool> FadeAsync(long request, double target)
    {
        double from = Opacity;
        long started = Stopwatch.GetTimestamp();
        return StartStep(() =>
        {
            if (request != _request) { CompleteStep(false); return; }
            double progress = Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds / FadeMilliseconds, 0, 1);
            Opacity = from + (target - from) * _ease.Ease(progress);
            if (progress >= 1) CompleteStep(true);
        });
    }

    private Task<bool> SettleAsync(long request, Func<string?> sample)
    {
        _previousSignature = null; _stableSamples = 0;
        _settleStarted = Stopwatch.GetTimestamp(); _lastSample = 0;
        return StartStep(() =>
        {
            if (request != _request) { CompleteStep(false); return; }
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_settleStarted, now).TotalMilliseconds >= SettleTimeoutMs)
            {
                CompleteStep(true);
                return;
            }
            if (_lastSample != 0 &&
                Stopwatch.GetElapsedTime(_lastSample, now).TotalMilliseconds < LayoutSampleIntervalMs) return;
            _lastSample = now;
            string? signature = sample();
            if (signature is null) { _previousSignature = null; _stableSamples = 0; return; }
            if (signature == _previousSignature) _stableSamples++;
            else { _previousSignature = signature; _stableSamples = 1; }
            if (_stableSamples >= StableLayoutSamples) CompleteStep(true);
        });
    }

    private Task<bool> StartStep(Action tick)
    {
        _step = new TaskCompletionSource<bool>(); _tick = tick;
        _clock.Start(); return _step.Task;
    }
    private void CompleteStep(bool success)
    {
        _clock.Stop(); _tick = null;
        var step = _step; _step = null; step?.TrySetResult(success);
    }
}
