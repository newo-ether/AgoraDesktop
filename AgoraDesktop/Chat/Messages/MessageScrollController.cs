using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgoraDesktop;

// One actor owns send feedback, attached streaming growth and explicit bottom seeks.
public sealed class MessageScrollController
{
    private enum Motion { None, Seek, Settle, Branch, Search }
    private enum TailMode { Inactive, Armed, Attached, Settling, Detached }
    private TailMode _tail;
    private readonly Func<bool> _blockedByUi;
    private readonly ScrollViewer _viewport;
    private readonly StackPanel _column;
    private readonly Func<bool> _generating, _reduced;
    private readonly Action _changed;
    private readonly FrameTimer _clock;
    private readonly SplineEasing _startup = MotionClock.Standard;
    private bool _hasNewerPage;
    public bool OwnsMotion => _opening || _mode != Motion.None;
    internal bool IdleHistory => !OwnsMotion && !Pinned && !_generating() && !_dragging && !_scrollbarHeld && !_scrollIdle.IsEnabled;
    public bool Pinned => _opening || _mode is Motion.Seek or Motion.Settle ||
        _mode == Motion.None && _tail is TailMode.Attached or TailMode.Settling;
    private Control? _anchor;
    private string? _conversation, _anchorId;
    private Motion _mode;
    private long _previous, _started, _settlingStarted;
    private int _stable, _blocked, _settlingStable;
    private bool _opening, _generationWasActive;
    private bool _stickToBottom = true;
    public void SetStickToBottom(bool enabled)
    {
        _stickToBottom = enabled;
        RefreshTail();
    }
    private readonly DispatcherTimer _scrollIdle = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private Point? _pointerStart;
    private bool _dragging, _blockedTail, _scrollbarHeld, _reachedEnd;

    public void UserScroll()
    {
        Release();
        _scrollIdle.Start();
    }

    public void ScrollbarHeld(bool held)
    {
        if (_scrollbarHeld == held) return;
        _scrollbarHeld = held;
        if (held) UserScroll();
        else RestartIdleTimer();
    }

    private void RestartIdleTimer()
    {
        _scrollIdle.Stop();
        _scrollIdle.Start();
    }

    // WebUI tail-follow.js separates a temporary scroll owner (open, seek,
    // branch, search) from the lifetime of the streaming answer. Recheck
    // proximity on handoff, not just after a user wheel event.
    private void RefreshTail()
    {
        if (_opening || _mode != Motion.None) return;
        bool live = _generating();
        if (_blockedTail || _hasNewerPage || _reduced() || _blockedByUi())
            _tail = live ? TailMode.Detached : TailMode.Inactive;
        else if (!live)
        {
            if (_tail == TailMode.Attached)
            {
                _tail = TailMode.Settling;
                _settlingStarted = Stopwatch.GetTimestamp();
                _settlingStable = 0;
            }
            else if (_tail != TailMode.Settling) _tail = TailMode.Inactive;
        }
        else if (!_stickToBottom) _tail = TailMode.Detached;
        else
        {
            if (_tail == TailMode.Settling) _tail = TailMode.Attached;
            if (_tail == TailMode.Inactive) _tail = TailMode.Armed;
            if (!_dragging && !_scrollbarHeld && !_scrollIdle.IsEnabled && (Error <= 48 || _reachedEnd))
                _tail = TailMode.Attached;
        }
        if (_tail == TailMode.Settling || _tail == TailMode.Attached && Error > .5) Wake();
        else _clock.Stop();
        _changed();
    }

    private bool CanMove(bool up) => up ? _viewport.Offset.Y > 0 : Error > .5;

    private double _lastExtent = -1, _lastHeight = -1;
    private Control? _branchTarget;
    private bool _branchArrived;
    private double _branchFrom, _branchDistance;
    private TaskCompletionSource<bool>? _branchCompletion;
    private Func<(double Error, bool Measured)?>? _searchTarget;
    private long _searchAfter;

    internal void WheelInput(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && SmoothScroll.OwnsVerticalWheel(_viewport, e) &&
            CanMove(e.Delta.Y > 0)) UserScroll();
    }

    public void FinishBranch(bool regenerating)
    {
        // A stream checkpoint can supersede the final branch reload. Drop
        // the old snapshot's block here. RefreshTail checks live UI blockers.
        _blockedTail = false;
        // A fast first chunk can already overflow the viewport while the old
        // answer is still mounted. A completed move targeted the empty turn's
        // bottom. Release() cancels that intent on any reader interruption.
        if (regenerating && _branchArrived && _generating() && !_scrollIdle.IsEnabled &&
            !_scrollbarHeld && !_dragging && _mode == Motion.None)
            _tail = TailMode.Attached;
        _branchArrived = false;
        RefreshTail();
    }

    public void SeekSearch(Func<(double Error, bool Measured)?> target, TimeSpan delay)
    {
        SmoothScroll.Stop(_viewport);
        Release(); _searchTarget = target;
        _started = Stopwatch.GetTimestamp(); _searchAfter = _started + (long)(delay.TotalSeconds * Stopwatch.Frequency);
        _stable = _blocked = 0; _mode = Motion.Search; Wake(); _changed();
    }

    public MessageScrollController(ScrollViewer viewport, StackPanel column, Func<bool> generating, Func<bool> reduced, Action changed, Func<bool> blockedByUi)
    {
        _viewport = viewport; _column = column; _generating = generating; _reduced = reduced; _changed = changed;
        _blockedByUi = blockedByUi;
        _clock = new FrameTimer(viewport, Tick);
        column.LayoutUpdated += (_, _) => LayoutChanged();
        viewport.SizeChanged += (_, _) => LayoutChanged();
        _scrollIdle.Tick += (_, _) =>
        {
            _scrollIdle.Stop();
            if (_dragging || _scrollbarHeld) return;
            RefreshTail();
            _reachedEnd = false;
        };
        viewport.ScrollChanged += (_, e) =>
        {
            // Only real movement extends the gesture. Streaming layout can add
            // several lines between reaching the bottom and scroll end.
            if (e.Source != viewport || e.OffsetDelta.Y == 0 ||
                !(_scrollIdle.IsEnabled || _dragging || _scrollbarHeld)) return;
            _reachedEnd = e.OffsetDelta.Y > 0 && Error <= .5;
            RestartIdleTimer();
        };
        viewport.AddHandler(InputElement.PointerWheelChangedEvent, WheelInput, RoutingStrategies.Tunnel, true);
        viewport.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Mouse) _pointerStart = e.GetPosition(viewport);
        }, RoutingStrategies.Tunnel);
        viewport.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (_pointerStart is not { } start || _dragging) return;
            var delta = e.GetPosition(viewport) - start;
            if (Math.Abs(delta.Y) > 6 && Math.Abs(delta.Y) > Math.Abs(delta.X))
            { _dragging = true; UserScroll(); }
        }, RoutingStrategies.Tunnel);
        void FinishDrag()
        {
            _pointerStart = null;
            if (_dragging) { _dragging = false; RestartIdleTimer(); }
        }
        viewport.AddHandler(InputElement.PointerReleasedEvent, (_, _) => FinishDrag(), RoutingStrategies.Tunnel, true);
        viewport.PointerCaptureLost += (_, _) => FinishDrag();
        viewport.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Source is Button or TextBox || (e.KeyModifiers & ~KeyModifiers.Shift) != 0) return;
            bool up = e.Key is Key.Up or Key.PageUp or Key.Home || e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if ((up || e.Key is Key.Down or Key.PageDown or Key.End or Key.Space) && CanMove(up)) UserScroll();
        }, RoutingStrategies.Tunnel);
        viewport.DetachedFromVisualTree += (_, _) => { _clock.Stop(); _scrollIdle.Stop(); };
    }

    public void Synchronize(string conversation, Control? anchor, bool hasRows, bool opening, bool branch = false, bool hasNewerPage = false)
    {
        _hasNewerPage = hasNewerPage;
        if (_conversation != conversation || !hasRows || branch || opening) SmoothScroll.Stop(_viewport);
        _blockedTail = branch;
        if (_conversation != conversation)
        {
            _searchTarget = null;
            _branchArrived = false;
            _branchCompletion?.TrySetResult(false); _branchCompletion = null; _branchTarget = null;
            _scrollIdle.Stop(); _reachedEnd = false; _dragging = false; _pointerStart = null;
            _conversation = conversation; _anchorId = null; _tail = TailMode.Inactive; _scrollbarHeld = false;
            _mode = Motion.None; _clock.Stop(); _opening = false;
        }
        if (!hasRows)
        {
            _scrollIdle.Stop(); _reachedEnd = _dragging = _scrollbarHeld = false; _pointerStart = null;
            _searchTarget = null;
            _branchArrived = false;
            _branchCompletion?.TrySetResult(false); _branchCompletion = null; _branchTarget = null;
            _anchor = null; _anchorId = null; _column.MinHeight = 0; _tail = TailMode.Inactive;
            _mode = Motion.None; _opening = false; _clock.Stop();
            return;
        }
        string? next = anchor?.Tag as string;
        bool newTurn = _anchorId != next;
        _anchor = anchor; _anchorId = next;
        UpdateMinimumHeight();
        if (_mode is Motion.Branch or Motion.Search) return;
        if (branch)
        {
            _tail = TailMode.Detached;
            _opening = false;
            _mode = Motion.None;
            _clock.Stop();
            return;
        }
        if (opening)
        {
            _opening = true; _mode = Motion.None; _stable = 0; Wake();
        }
        else if (newTurn)
        {
            if (_reduced()) { _opening = true; _mode = Motion.None; _stable = 0; Wake(); }
            else SeekBottom();
        }
        else RefreshTail();
    }

    private void UpdateMinimumHeight()
    {
        // Reserve a viewport from the last turn, independent of reply height.
        // A spacer measured AFTER removing the old answer lets ScrollViewer
        // clamp the offset for one frame, especially when the next reply is short.
        double height = _hasNewerPage || _anchor is null || _anchor.Parent != _column ? 0 :
            _anchor.Bounds.Top + Math.Max(0, _viewport.Viewport.Height - _column.Margin.Top - _column.Margin.Bottom);
        if (Math.Abs(_column.MinHeight - height) > .01) _column.MinHeight = height;
    }

    private void LayoutChanged()
    {
        UpdateMinimumHeight();
        double extent = _viewport.Extent.Height, heightNow = _viewport.Viewport.Height;
        if (_lastExtent == extent && _lastHeight == heightNow) return;
        _lastExtent = extent; _lastHeight = heightNow;
        if (_mode == Motion.None && !_opening) RefreshTail();
        else _changed();
    }

    public void SeekBottom()
    {
        SmoothScroll.Stop(_viewport);
        _blockedTail = false; _scrollIdle.Stop(); _reachedEnd = false;
        _tail = TailMode.Inactive; _opening = false;
        if (_reduced()) { _mode = Motion.None; PlaceBottom(); _changed(); return; }
        _mode = Motion.Seek; _started = _previous = Stopwatch.GetTimestamp();
        _stable = _blocked = 0; _generationWasActive = _generating(); Wake(); _changed();
    }

    public Task<bool> ScrollBranchAsync(Control target)
    {
        Release();
        SmoothScroll.Stop(_viewport);
        _branchTarget = target; _branchFrom = _viewport.Offset.Y;
        double currentTop = 0;
        for (var current = target; current is not null && !ReferenceEquals(current, _column); current = current.Parent as Control)
            currentTop += current.Bounds.Y;
        _branchDistance = currentTop - _branchFrom;
        _branchCompletion = new TaskCompletionSource<bool>();
        _started = Stopwatch.GetTimestamp(); _mode = Motion.Branch;
        Wake(); _changed();
        return _branchCompletion.Task;
    }

    public void Release()
    {
        _scrollIdle.Stop(); _reachedEnd = false;
        _branchArrived = false;
        _branchCompletion?.TrySetResult(false); _branchCompletion = null; _branchTarget = null;
        _searchTarget = null;
        _tail = TailMode.Detached; _opening = false; _mode = Motion.None; _clock.Stop(); _changed();
    }

    private void Wake()
    {
        if (_clock.IsEnabled) return;
        _previous = Stopwatch.GetTimestamp(); _clock.Start();
    }

    private double Error => Math.Max(0, _viewport.Extent.Height - _viewport.Viewport.Height - _viewport.Offset.Y);
    private void PlaceBottom() => _viewport.Offset = new Vector(_viewport.Offset.X, Math.Max(0, _viewport.Extent.Height - _viewport.Viewport.Height));
    private double ScrollBy(double step)
    {
        double before = _viewport.Offset.Y;
        _viewport.Offset = new Vector(_viewport.Offset.X, Math.Clamp(before + step, 0, Math.Max(0, _viewport.Extent.Height - _viewport.Viewport.Height)));
        return Math.Abs(_viewport.Offset.Y - before);
    }
    private static double Step(double error, double elapsed, double tau, double maximumVelocity) =>
        Math.Clamp(error * (1 - Math.Exp(-elapsed / tau)), -Math.Max(2, maximumVelocity * elapsed), Math.Max(2, maximumVelocity * elapsed));

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp(Stopwatch.GetElapsedTime(_previous, now).TotalSeconds, .001, .05);
        _previous = now;
        if (_mode == Motion.Branch)
        {
            if (_branchTarget?.Parent is null) { Release(); return; }
            double progress = _reduced() ? 1 : Math.Clamp(Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds / 600, 0, 1);
            _viewport.Offset = new Vector(_viewport.Offset.X, Math.Max(0, _branchFrom + _branchDistance * MotionClock.Bezier(.3, 0, 0, 1).Ease(progress)));
            if (progress >= 1)
            {
                _mode = Motion.None; _clock.Stop(); _branchTarget = null; _branchArrived = true;
                var completion = _branchCompletion; _branchCompletion = null; completion?.TrySetResult(true);
            }
            _changed(); return;
        }
        if (_mode == Motion.Search)
        {
            if (Stopwatch.GetElapsedTime(_started, now).TotalSeconds >= 30) { Release(); return; }
            if (now < _searchAfter) return;
            if (_searchTarget?.Invoke() is not { } target) return;
            double height = Math.Max(1, _viewport.Viewport.Height);
            if (Math.Abs(target.Error) <= 1.5) _stable++; else _stable = 0;
            double maximum = Math.Max(1, height * (target.Measured ? 16 : 52) * dt);
            double step = _reduced() ? target.Error : Math.Sign(target.Error) * Math.Min(
                Math.Abs(target.Error) * (1 - Math.Exp(-dt / (target.Measured ? .09 : .16))), Math.Min(maximum, height * .82));
            if (Math.Abs(target.Error) > 1.5) _blocked = ScrollBy(step) <= .05 ? _blocked + 1 : 0;
            if (_stable >= 4 || _blocked >= 12) { _mode = Motion.None; _searchTarget = null; _clock.Stop(); }
            _changed(); return;
        }
        if (!Pinned) { _clock.Stop(); return; }
        if (_opening)
        {
            double before = Error; PlaceBottom();
            _stable = before <= 1 ? _stable + 1 : 0;
            if (_stable >= 2) { _opening = false; _clock.Stop(); RefreshTail(); }
            _changed(); return;
        }
        double error = Error, viewport = Math.Max(1, _viewport.Viewport.Height);
        if (_mode == Motion.None)
        {
            if (_blockedByUi() || _generating() != (_tail == TailMode.Attached))
            {
                RefreshTail();
                if (!Pinned) return;
            }
            if (error > .5) ScrollBy(Step(error, dt, .055, 2800));
            if (_tail == TailMode.Settling)
            {
                _settlingStable = error <= 2 ? _settlingStable + 1 : 0;
                double age = Stopwatch.GetElapsedTime(_settlingStarted, now).TotalMilliseconds;
                if (age >= 1600 || age >= 700 && _settlingStable >= 8)
                {
                    _tail = TailMode.Inactive;
                    _clock.Stop();
                }
            }
            else if (Error <= .5) _clock.Stop();
            _changed();
            return;
        }
        bool generating = _generating();
        _generationWasActive |= generating;
        if (_mode == Motion.Seek)
        {
            double age = Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds;
            if (age > 30_000) { _mode = Motion.None; _clock.Stop(); _changed(); return; }
            if (error <= 1.5)
            {
                ScrollBy(error);
                if (++_stable >= 4)
                {
                    if (generating) { _mode = Motion.None; RefreshTail(); return; }
                    _mode = Motion.Settle; _settlingStarted = now; _settlingStable = 0;
                }
            }
            else
            {
                _stable = 0;
                double step = Step(error, dt, .09, viewport * 16) * _startup.Ease(Math.Clamp(age / 240, 0, 1));
                step = Math.Clamp(step, -viewport * .82, viewport * .82);
                if (Math.Abs(step) > .05) _blocked = ScrollBy(step) <= .05 ? _blocked + 1 : 0;
                if (_blocked >= 12) { _mode = Motion.None; _clock.Stop(); }
            }
        }
        else if (_mode == Motion.Settle)
        {
            if (generating || error > 1.5)
            {
                _mode = Motion.Seek; _started = now; _stable = _blocked = 0;
            }
            else
            {
                double age = Stopwatch.GetElapsedTime(_settlingStarted, now).TotalMilliseconds;
                _settlingStable++;
                if (age >= 1600 || age >= (_generationWasActive ? 700 : 192) && _settlingStable >= 6)
                {
                    _mode = Motion.None;
                    _clock.Stop();
                    RefreshTail();
                }
            }
        }
        _changed();
    }
}
