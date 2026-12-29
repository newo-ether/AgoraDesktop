using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebMessageScroll? _messageScrollMotion;
    private MessageViewport _viewport = null!;
    private readonly ScaleTransform _bottomScale = new(.6, .6);
    private FrameTimer? _bottomAppearance;
    private FrameTimer? _drawerFade;
    private bool _bottomShown;
    private double _drawerTop, _drawerBottom;
    private string? _bottomConversation;
    private double _bottomTop, _bottomTravel;
    private bool _bottomHeading, _bottomNear = true;

    private void TrackScrollBottom()
    {
        if (_bottomConversation != _conversationId)
        {
            _bottomConversation = _conversationId;
            _bottomTop = MessageScroll.Offset.Y; _bottomTravel = 0; _bottomHeading = false; _bottomNear = true;
        }
        double delta = MessageScroll.Offset.Y - _bottomTop;
        if (delta != 0 && _messageScrollMotion?.OwnsMotion != true)
        {
            _bottomTravel = Math.Sign(delta) == Math.Sign(_bottomTravel) ? _bottomTravel + delta : delta;
            if (Math.Abs(_bottomTravel) >= 32) { _bottomHeading = _bottomTravel > 0; _bottomTravel = 0; }
        }
        _bottomTop = MessageScroll.Offset.Y;
        UpdateScrollBottom();
    }

    private void InitializeScrollPresentation()
    {
        _messageScrollMotion = new WebMessageScroll(MessageScroll, MessageColumn,
            () => _graph?.Runs.Any(run => run.IsLive) == true, () => ReducedMotion, UpdateScrollBottom,
            () => _branchVisual is not null || ConversationSwitching || _loadingConversation || _viewport?.Paging == true ||
                _composerSends.IsStopping(_conversationId) || !string.IsNullOrWhiteSpace(_threadSearch?.Field.Text));
        BottomSurface.Opacity = 0;
        BottomSurface.RenderTransform = _bottomScale;
        BottomSurface.RenderTransformOrigin = RelativePoint.Center;
        SmoothScroll.Attach(MessageScroll, () => ReducedMotion);
        SmoothScroll.Attach(DrawerScroll, () => ReducedMotion);
        // Preserve native horizontal wheel and touchpad handling in the attachment strip.
        var messageBar = WebOverlayScrollBar.Attach(MessageScroll, () => ReducedMotion);
        messageBar.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(messageBar).Properties.IsLeftButtonPressed) _messageScrollMotion.ScrollbarHeld(true);
        }, RoutingStrategies.Tunnel, true);
        messageBar.AddHandler(PointerWheelChangedEvent, _messageScrollMotion.WheelInput, RoutingStrategies.Tunnel, true);
        messageBar.AddHandler(PointerReleasedEvent, (_, _) => _messageScrollMotion.ScrollbarHeld(false), RoutingStrategies.Tunnel, true);
        messageBar.PointerCaptureLost += (_, _) => _messageScrollMotion.ScrollbarHeld(false);
        WebOverlayScrollBar.Attach(DrawerScroll, () => ReducedMotion);
        DrawerScroll.ScrollChanged += (_, _) => { UpdateDrawerViewport(); UpdateDrawerFade(); };
        DrawerScroll.SizeChanged += (_, _) => { UpdateDrawerViewport(); UpdateDrawerFade(); };
        MessageScroll.SizeChanged += (_, _) => UpdateMessageMask();
        Closed += (_, _) => { _bottomAppearance?.Stop(); _drawerFade?.Stop(); };
        _viewport = new(this, _messageScrollMotion, () => ReducedMotion, CurrentReading, _messageRows, _markdownBodies);
        _viewport.PageChanged += RenderGraph;
        _viewport.VisibleRowsChanged += rows => RealizeMessageRows(rows, null, viewportOnly: true);
        _viewport.ReadFailed += Notice;
    }

    private void SetScrollBottomVisible(bool visible)
    {
        if (_bottomShown == visible) return;
        _bottomShown = visible;
        if (visible && !ScrollBottomSlot.IsVisible) _bottomScale.ScaleX = _bottomScale.ScaleY = ReducedMotion ? 1 : .6;
        ScrollBottomSlot.IsVisible = true;
        ScrollBottomSlot.IsHitTestVisible = visible;
        ScrollBottomButton.Focusable = visible;
        AutomationProperties.SetAccessibilityView(ScrollBottomSlot, visible ? AccessibilityView.Default : AccessibilityView.Raw);
        _bottomAppearance?.Stop();
        double fromAlpha = BottomSurface.Opacity, fromScale = _bottomScale.ScaleX;
        double toScale = ReducedMotion || visible ? 1 : .6;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var ease = MotionClock.Standard;
        _bottomAppearance = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / 400);
            double progress = ease.Ease(elapsed);
            BottomSurface.Opacity = fromAlpha + ((visible ? 1 : 0) - fromAlpha) * progress;
            _bottomScale.ScaleX = _bottomScale.ScaleY = ReducedMotion ? 1 : fromScale + (toScale - fromScale) * progress;
            double a = BottomSurface.Opacity;
            BottomSurface.BoxShadow = new BoxShadows(
                new BoxShadow { OffsetY = a, Blur = 3 * a, Color = Color.FromArgb((byte)Math.Round(85 * a), 0, 0, 0) },
                [new BoxShadow { OffsetY = 4 * a, Blur = 8 * a, Spread = 3 * a, Color = Color.FromArgb((byte)Math.Round(34 * a), 0, 0, 0) }]);
            if (elapsed < 1) return;
            _bottomAppearance?.Stop(); ScrollBottomSlot.IsVisible = visible;
        });
        _bottomAppearance.Start();
    }

    internal (double Top, double Bottom) SelectionInsets(ScrollViewer viewer) =>
        viewer == MessageScroll ? (TopBar.Bounds.Bottom, _composerExpanded ? 0 : ComposerHost.Bounds.Height) : (0, 0);

    internal void BeginSelectionScroll(ScrollViewer viewer)
    {
        if (viewer == MessageScroll) _messageScrollMotion?.UserScroll();
    }

    private void UpdateMessageMask()
    {
        if (MessageScroll is null || MessageScroll.Bounds.Height <= 0) return;
        double height = MessageScroll.Bounds.Height;
        double bottom = _composerExpanded ? 0 : ComposerHost.Bounds.Height;
        double start = Math.Clamp((height - bottom) / height, 0, 1);
        double end = Math.Clamp((height - bottom + 40) / height, start, 1);
        MessageScroll.OpacityMask = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = new GradientStops
            { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Black, start),
                new GradientStop(Colors.Transparent, end), new GradientStop(Colors.Transparent, 1) } };
    }

    private void UpdateDrawerFade()
    {
        if (DrawerScroll is null) return;
        _drawerFade?.Stop();
        double topTarget = DrawerScroll.Offset.Y <= 2 ? 0 : 1;
        double bottomTarget = DrawerScroll.Extent.Height - DrawerScroll.Viewport.Height - DrawerScroll.Offset.Y <= 2 ? 0 : 1;
        double topFrom = _drawerTop, bottomFrom = _drawerBottom;
        var started = DateTime.UtcNow;
        var ease = MotionClock.Standard;
        void Paint(double progress)
        {
            _drawerTop = topFrom + (topTarget - topFrom) * progress;
            _drawerBottom = bottomFrom + (bottomTarget - bottomFrom) * progress;
            double edge = Math.Min(.5, 40 / Math.Max(1, DrawerScroll.Bounds.Height));
            DrawerScroll.OpacityMask = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = new GradientStops {
                    new GradientStop(Color.FromArgb((byte)Math.Round(255 * (1 - _drawerTop)), 0, 0, 0), 0),
                    new GradientStop(Colors.Black, edge), new GradientStop(Colors.Black, 1 - edge),
                    new GradientStop(Color.FromArgb((byte)Math.Round(255 * (1 - _drawerBottom)), 0, 0, 0), 1) } };
        }
        _drawerFade = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 200);
            Paint(ease.Ease(elapsed));
            if (elapsed >= 1) _drawerFade?.Stop();
        });
        _drawerFade.Start();
    }

    private ReadingPosition CurrentReading() => new(_conversationId, _selectionEpoch, _loadingConversation,
        ConversationSwitching, _branchVisual != null, _viewport.Mount.Active,
        !string.IsNullOrWhiteSpace(_threadSearch?.Field.Text),
        _threadMatch >= 0 && _threadMatch < _threadMatches.Count ? _threadMatches[_threadMatch].MessageId : null,
        _branchVisual?.TargetUser, _switchDestination,
        _switchDestination is { } destination ? CoverScrollTargetId(destination) : null);

    private void ScrollBottom(object? sender, RoutedEventArgs e) => _viewport.SeekTailPage();
    private void UpdateScrollBottom()
    {
        if (ScrollBottomButton is null) return;
        double remaining = MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y;
        _bottomNear = _viewport?.HasNewer != true && remaining <= (_bottomNear ? 96 : 48);
        SetScrollBottomVisible(!ConversationSwitching && string.IsNullOrWhiteSpace(_threadSearch?.Field.Text) && _graph is not null && _bottomHeading && !_bottomNear &&
            _messageScrollMotion?.OwnsMotion != true && !(_messageScrollMotion?.Pinned == true && _graph.Runs.Any(run => run.IsLive)));
        ScrollBottomSlot.Margin = new Thickness(0, 0, 0, ComposerHost.Bounds.Height + InteractionHost.Lift + 8);
        UpdateMessageMask();
    }
}
