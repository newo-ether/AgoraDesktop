using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private double _detailFraction;
    private double _detailVelocity;
    private double _detailTarget;
    private bool _detailClosing;
    private long _detailLastTick;
    private FrameTimer? _detailTimer;
    private IInputElement? _detailFocusReturn;
    private Point? _detailDrag;
    private double _detailDragFraction;
    private bool _suppressDetailClick;

    private void InitializeDetails()
    {
        _detailTimer = new FrameTimer(this, TickDetails);
        DetailContent.SizeChanged += (_, _) =>
        {
            if (_composerSettingsSheet && DetailLayer.IsVisible && !_detailClosing) DrawDetails();
        };
        DetailHandle.PointerPressed += (_, e) =>
        {
            if (_detailClosing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _detailTimer.Stop(); _detailVelocity = 0;
            _detailDrag = e.GetPosition(this); _detailDragFraction = _detailFraction;
            e.Pointer.Capture(DetailHandle);
        };
        DetailHandle.PointerMoved += (_, e) =>
        {
            if (_detailDrag is not { } start) return;
            _detailFraction = Math.Clamp(_detailDragFraction + (start.Y - e.GetPosition(this).Y) / Math.Max(1, ClientSize.Height), 0, .94);
            DrawDetails();
        };
        DetailHandle.PointerReleased += (_, e) =>
        {
            if (_detailDrag is not { } start) return;
            double delta = e.GetPosition(this).Y - start.Y;
            _detailDrag = null; e.Pointer.Capture(null);
            if (Math.Abs(delta) > 24)
            {
                _suppressDetailClick = true;
                if (delta > 0 && _detailFraction <= .45) { HideDetails(); return; }
                _detailsExpanded = delta < 0 && _detailFraction > .45;
            }
            AnimateDetails(_detailsExpanded ? .94 : .45);
        };
        DetailHandle.PointerCaptureLost += (_, _) =>
        {
            if (_detailDrag is null) return;
            _detailDrag = null; AnimateDetails(_detailsExpanded ? .94 : .45);
        };
        DetailScroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (_detailClosing || e.KeyModifiers != KeyModifiers.None || !SmoothScroll.OwnsVerticalWheel(DetailScroll, e)) return;
            if (e.Delta.Y > 0 && DetailScroll.Offset.Y <= 0 && _detailsExpanded)
            {
                SmoothScroll.Stop(DetailScroll);
                _detailsExpanded = false; AnimateDetails(.45); e.Handled = true;
            }
            else if (e.Delta.Y < 0 && !_detailsExpanded)
            {
                SmoothScroll.Stop(DetailScroll);
                _detailsExpanded = true; AnimateDetails(.94); e.Handled = true;
            }
        }, RoutingStrategies.Bubble, true);
        Closed += (_, _) => { _detailTimer.Stop(); _detailPageTimer?.Stop(); };
    }

    private void AnimateDetails(double target)
    {
        _detailTarget = target;
        if (ReducedMotion)
        {
            _detailFraction = target; _detailVelocity = 0; DrawDetails();
            if (_detailClosing) FinishDetailsClose();
            return;
        }
        _detailLastTick = Stopwatch.GetTimestamp();
        _detailTimer!.Start();
    }

    private void TickDetails()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Math.Clamp((double)(now - _detailLastTick) / Stopwatch.Frequency, 0, .05);
        _detailLastTick = now;
        int steps = Math.Max(1, (int)Math.Ceiling(elapsed / .004));
        double dt = elapsed / steps;
        for (int i = 0; i < steps; i++)
        {
            _detailVelocity += (350 * (_detailTarget - _detailFraction) - 2 * .9 * Math.Sqrt(350) * _detailVelocity) * dt;
            _detailFraction += _detailVelocity * dt;
        }
        if (Math.Abs(_detailTarget - _detailFraction) < .001 && Math.Abs(_detailVelocity) < .001)
        {
            _detailFraction = _detailTarget; _detailVelocity = 0; _detailTimer!.Stop();
        }
        DrawDetails();
        if (_detailClosing && !_detailTimer!.IsEnabled) FinishDetailsClose();
    }

    private void DrawDetails()
    {
        double height = ClientSize.Height * _detailFraction;
        if (_composerSettingsSheet)
        {
            // The composer settings sheet wraps content up to half the window, then expands to fit.
            double full = Math.Min(DetailLayer.Bounds.Height > 0 ? DetailLayer.Bounds.Height : ClientSize.Height, 48 + DetailContent.DesiredSize.Height);
            double partial = Math.Min(full, ClientSize.Height / 2);
            height = _detailFraction <= .45 ? partial * _detailFraction / .45
                : partial + (full - partial) * (_detailFraction - .45) / (.94 - .45);
        }
        DetailSurface.Height = Math.Max(0, height);
        double shade = _composerSettingsSheet ? Math.Min(1, height / (48 + DetailContent.DesiredSize.Height)) : _detailFraction;
        DetailBackdrop.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(Math.Round(shade * .32 * 255), 0, 255), 0, 0, 0));
    }

    private void FinishDetailsClose()
    {
        _detailTimer!.Stop(); DetailLayer.IsVisible = false; _detailClosing = false;
        DetailSurface.IsHitTestVisible = true; UpdateDrawer();
        if (_detailFocusReturn is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control) control.Focus();
        else DraftInput.Focus();
        if (_pendingCitation is { } url) { _pendingCitation = null; OpenCitation(url); }
    }
}
