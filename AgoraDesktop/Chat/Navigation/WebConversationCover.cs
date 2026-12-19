using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

// sync.js owns one identified cover barrier; a superseded request can never reveal a newer one.
public sealed class WebConversationCover : Border
{
    private readonly FrameTimer _clock;
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly Grid _range = new();
    private readonly WebCircularProgress _spinner;
    private TaskCompletionSource<bool>? _step;
    private Action? _tick;
    private long _request;
    public bool Active { get; private set; }
    public string Phase { get; private set; } = "idle";
    public event Action? Changed;

    public WebConversationCover(bool reduced)
    {
        Name = "ConversationCover"; IsVisible = false; Opacity = 0;
        this.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        _spinner = new WebCircularProgress(48, 5, reduced)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsPaused = true
        };
        _spinner.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        _range.Children.Add(_spinner); Child = _range;
        _clock = new FrameTimer(this, () => _tick?.Invoke());
        PointerPressed += (_, e) => e.Handled = true;
        PointerWheelChanged += (_, e) => e.Handled = true;
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    public void SetRange(double top, double bottom) => _range.Margin = new Thickness(0, top, 0, bottom);

    public async Task RunAsync(Func<Task> mutation, Func<bool> ready, Func<string> geometry)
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
        if (!await SettleAsync(request, ready, geometry)) return;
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
            double progress = Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds / 200, 0, 1);
            Opacity = from + (target - from) * _ease.Ease(progress);
            if (progress >= 1) CompleteStep(true);
        });
    }

    private Task<bool> SettleAsync(long request, Func<bool> ready, Func<string> geometry)
    {
        string? previous = null;
        return StartStep(() =>
        {
            if (request != _request) { CompleteStep(false); return; }
            if (!ready()) { previous = null; return; }
            string current = geometry();
            if (current == previous) CompleteStep(true);
            else previous = current;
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
