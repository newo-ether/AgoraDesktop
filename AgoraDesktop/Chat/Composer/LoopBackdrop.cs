using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed class LoopBackdrop(
    Grid rise, TextBlock label, AutomationStore automation, ILoopSignals signals, Action<string> stop,
    Func<string> current, Func<bool> reducedMotion, Action<string> notice)
{
    private bool _closed;
    private readonly DispatcherTimer _loopCountdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private ConversationLoop? _activeLoop;
    private bool _loopRunning;
    private string? _loopOwner;
    private long _loopRequest;
    private FrameTimer? _loopMotion;

    internal void Attach(MaterialIcon LoopGlyph, MaterialIcon StopLoopGlyph, MaterialButton LoopStop)
    {
        LoopGlyph.Data = StreamGeometry.Parse(RoundedIcons.Repeat);
        StopLoopGlyph.Data = StreamGeometry.Parse(RoundedIcons.StopCircle);
        LoopStop.Click += async (_, _) =>
        {
            if (_activeLoop is not { } loop || loop.ConversationId != current()) return;
            try { await Task.Run(() => stop(loop.ConversationId)); }
            catch (Exception error) { notice(error.Message); }
        };
        _loopCountdown.Tick += (_, _) => UpdateLoopCountdown();
        signals.LoopChanged += LoopChanged;
        signals.AutomationFailed += ShowAutomationFailure;
    }

    internal void Close()
    {
        signals.LoopChanged -= LoopChanged;
        signals.AutomationFailed -= ShowAutomationFailure;
        _closed = true;
        ++_loopRequest;
        _loopMotion?.Stop();
        _loopCountdown.Stop();
    }

    private AutomationFailure? _shownLoopFailure;

    internal void ShowAutomationFailure(AutomationFailure failure) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        bool loop = failure.Key.StartsWith("loop:", StringComparison.Ordinal);
        if (loop)
        {
            if (failure.Key != "loop:" + current() || failure == _shownLoopFailure) return;
            _shownLoopFailure = failure;
        }
        notice(UiText.Get("Automation") + " · " + TaskPresentation.AutomationFailureLabel(failure));
    });

    internal void LoopChanged(string id) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed && current() == id) Refresh(true);
    });

    internal async void Refresh(bool force = false)
    {
        string id = current();
        if (_loopOwner == id && !force) return;
        if (_loopOwner != id)
        {
            _loopOwner = id;
            _shownLoopFailure = null;
            _loopMotion?.Stop();
            _loopCountdown.Stop();
            _activeLoop = null;
            rise.IsVisible = false;
            rise.Height = 0;
        }
        long request = ++_loopRequest;
        try
        {
            var state = await Task.Run(() => automation.ReadLoopOverview(id));
            if (_closed || request != _loopRequest || id != current()) return;
            if (state.Failure != null) ShowAutomationFailure(state.Failure);
            bool wasActive = _activeLoop is not null;
            _activeLoop = state.Loop;
            _loopRunning = state.Running;
            _loopCountdown.Stop();
            UpdateLoopCountdown();
            if (_activeLoop is not null && !_loopRunning) _loopCountdown.Start();
            if (wasActive != (_activeLoop is not null)) AnimateLoop(_activeLoop is not null);
        }
        catch (Exception error)
        {
            if (!_closed && request == _loopRequest) { _loopOwner = null; notice(error.Message); }
        }
    }

    internal void UpdateLoopCountdown()
    {
        if (_activeLoop is not { } loop) return;
        long seconds = Math.Max(0, (long)((loop.NextFireAt ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow).TotalSeconds);
        string remaining = seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
        string status = _loopRunning ? UiText.Get("Loop running…") : UiText.Get("Next in %1$s").Replace("%1$s", remaining);
        string cycle = UiText.Get("Cycle %1$d/%2$d").Replace("%1$d", loop.CycleCount.ToString()).Replace("%2$d", loop.MaxCycles.ToString());
        label.Text = $"{status} · {cycle}";
    }

    private void AnimateLoop(bool opening)
    {
        _loopMotion?.Stop();
        bool fade = reducedMotion();
        double start = rise.IsVisible ? fade ? rise.Opacity : rise.Height / 38 : 0;
        double end = opening ? 1 : 0;
        rise.IsVisible = true;
        rise.IsHitTestVisible = opening;
        var easing = MotionClock.Standard;
        long began = Stopwatch.GetTimestamp();
        void Paint(double value)
        {
            rise.Height = 38 * (fade ? end : value);
            rise.Opacity = fade ? value : 1;
        }
        Paint(start);
        _loopMotion = new FrameTimer(rise, () =>
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(began).TotalMilliseconds / (fade ? opening ? 180 : 140 : 300));
            Paint(start + (end - start) * (fade ? t : easing.Ease(t)));
            if (t < 1) return;
            _loopMotion!.Stop();
            rise.IsVisible = opening;
        });
        _loopMotion.Start();
    }
}
