using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly DispatcherTimer _loopCountdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private ConversationLoop? _activeLoop;
    private bool _loopRunning;
    private string? _loopOwner;
    private long _loopRequest;
    private FrameTimer? _loopMotion;

    private void InitializeLoopBackdrop()
    {
        LoopGlyph.Data = StreamGeometry.Parse(RoundedIcons.Repeat);
        StopLoopGlyph.Data = StreamGeometry.Parse(RoundedIcons.StopCircle);
        LoopStop.Click += async (_, _) =>
        {
            if (_activeLoop is not { } loop || loop.ConversationId != _conversationId) return;
            try { await Task.Run(() => _runtime.StopLoop(loop.ConversationId)); }
            catch (Exception error) { Notice(error.Message); }
        };
        _loopCountdown.Tick += (_, _) => UpdateLoopCountdown();
        _runtime.LoopChanged += LoopChanged;
        _runtime.AutomationFailed += ShowAutomationFailure;
        Closed += (_, _) =>
        {
            _runtime.LoopChanged -= LoopChanged;
            _runtime.AutomationFailed -= ShowAutomationFailure;
            ++_loopRequest;
            _loopMotion?.Stop();
            _loopCountdown.Stop();
        };
    }

    private AutomationFailure? _shownLoopFailure;

    private void ShowAutomationFailure(AutomationFailure failure) => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed) return;
        bool loop = failure.Key.StartsWith("loop:", StringComparison.Ordinal);
        if (loop)
        {
            if (failure.Key != "loop:" + _conversationId || failure == _shownLoopFailure) return;
            _shownLoopFailure = failure;
        }
        Notice(UiText.Get("Automation") + " · " + TaskPresentation.AutomationFailureLabel(failure));
    });

    private void LoopChanged(string id) => Dispatcher.UIThread.Post(() =>
    {
        if (!_windowClosed && _conversationId == id) RefreshLoopBackdrop(true);
    });

    private async void RefreshLoopBackdrop(bool force = false)
    {
        string id = _conversationId;
        if (_loopOwner == id && !force) return;
        if (_loopOwner != id)
        {
            _loopOwner = id;
            _shownLoopFailure = null;
            _loopMotion?.Stop();
            _loopCountdown.Stop();
            _activeLoop = null;
            LoopRise.IsVisible = false;
            LoopRise.Height = 0;
        }
        long request = ++_loopRequest;
        try
        {
            var state = await Task.Run(() => _runtime.Automation.ReadLoopOverview(id));
            if (_windowClosed || request != _loopRequest || id != _conversationId) return;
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
            if (!_windowClosed && request == _loopRequest) { _loopOwner = null; Notice(error.Message); }
        }
    }

    private void UpdateLoopCountdown()
    {
        if (_activeLoop is not { } loop) return;
        long seconds = Math.Max(0, (long)((loop.NextFireAt ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow).TotalSeconds);
        string remaining = seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
        string status = _loopRunning ? UiText.Get("Loop running…") : UiText.Get("Next in %1$s").Replace("%1$s", remaining);
        string cycle = UiText.Get("Cycle %1$d/%2$d").Replace("%1$d", loop.CycleCount.ToString()).Replace("%2$d", loop.MaxCycles.ToString());
        LoopLabel.Text = $"{status} · {cycle}";
    }

    private void AnimateLoop(bool opening)
    {
        _loopMotion?.Stop();
        bool fade = ReducedMotion;
        double start = LoopRise.IsVisible ? fade ? LoopRise.Opacity : LoopRise.Height / 38 : 0;
        double end = opening ? 1 : 0;
        LoopRise.IsVisible = true;
        LoopRise.IsHitTestVisible = opening;
        var easing = MotionClock.Standard;
        long began = Stopwatch.GetTimestamp();
        void Paint(double value)
        {
            LoopRise.Height = 38 * (fade ? end : value);
            LoopRise.Opacity = fade ? value : 1;
        }
        Paint(start);
        _loopMotion = new FrameTimer(this, () =>
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(began).TotalMilliseconds / (fade ? opening ? 180 : 140 : 300));
            Paint(start + (end - start) * (fade ? t : easing.Ease(t)));
            if (t < 1) return;
            _loopMotion!.Stop();
            LoopRise.IsVisible = opening;
        });
        _loopMotion.Start();
    }
}
