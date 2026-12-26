using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private MessageRail _rail = null!;
    private readonly Dictionary<string, StoredMessage> _railRows = new(StringComparer.Ordinal);
    private string? _railDestination;
    private IPointer? _middlePointer;
    private Point _middleOrigin;
    private double _middleDistance, _middleVelocity;
    private long _middleTime;
    private FrameTimer _middleClock = null!;
    private readonly Border _middleMarker = new()
    {
        Name = "AutoScrollOrigin", IsVisible = false, Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
        IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top, BorderThickness = new Thickness(1),
        BoxShadow = BoxShadows.Parse("0 2 8 0 #30000000")
    };

    private WebIcon ScrollChevron(string path, double y)
    {
        var icon = new WebIcon
        {
            Width = 22, Height = 22, Data = StreamGeometry.Parse(path),
            RenderTransform = new TranslateTransform(0, y)
        };
        icon.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        return icon;
    }

    private readonly Grid _middleLayer = new()
    {
        Background = Brushes.Transparent, IsVisible = false, ZIndex = 8, Cursor = new Cursor(StandardCursorType.None)
    };
    private readonly WebIcon _middleArrow = new()
    {
        Name = "AutoScrollDirection", Width = 32, Height = 32, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        Data = StreamGeometry.Parse(RoundedIcons.KeyboardArrowUp)
    };

    private void InitializeReadingControls()
    {
        _rail = new MessageRail(JumpToUser, id =>
        {
            if (!_railRows.TryGetValue(id, out var row)) return "";
            string text = StringValue(row.Payload.Element, "text");
            return string.IsNullOrWhiteSpace(text) ? UiText.Get("Attach File") : text;
        }, () => ReducedMotion);
        ChatBody.Children.Add(_rail);
        ChatBody.Children.Add(_rail.Preview);

        var dot = new Border { Width = 4, Height = 4, CornerRadius = new CornerRadius(2) };
        dot.Bind(Border.BackgroundProperty, this.GetResourceObservable("Primary"));
        _middleMarker.Child = new Grid
        {
            Children = { ScrollChevron(RoundedIcons.KeyboardArrowUp, -7), dot, ScrollChevron(RoundedIcons.KeyboardArrowDown, 7) }
        };
        _middleMarker.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceHigh"));
        _middleMarker.Bind(Border.BorderBrushProperty, this.GetResourceObservable("OutlineVariant"));
        _middleArrow.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        _middleLayer.Children.Add(_middleMarker);
        _middleLayer.Children.Add(_middleArrow);
        ChatBody.Children.Add(_middleLayer);
        _middleClock = new FrameTimer(MessageScroll, MiddleTick);
        MessageScroll.ScrollChanged += (_, _) => MarkReadingPosition();
        MessageColumn.LayoutUpdated += (_, _) => MarkReadingPosition();
        // Mouse capture is released by the platform on button-up. The mode
        // belongs to the window until the next press, including outside the chat.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (_middlePointer == null) return;
            StopMiddle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        ChatBody.AddHandler(PointerPressedEvent, StartMiddle, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_middlePointer != e.Pointer) return;
            Point p = e.GetPosition(ChatBody);
            _middleDistance = p.Y - _middleOrigin.Y;
            _middleArrow.IsVisible = Math.Abs(_middleDistance) > 8;
            _middleArrow.RenderTransform = new RotateTransform(_middleDistance > 0 ? 180 : 0);
            _middleArrow.Margin = new Thickness(p.X - _middleArrow.Width / 2, p.Y - _middleArrow.Height / 2, 0, 0);
        }, RoutingStrategies.Tunnel, true);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (_middlePointer == null || e.Key != Key.Escape) return;
            StopMiddle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        Deactivated += (_, _) => StopMiddle();
        Closed += (_, _) => StopMiddle();
    }

    private void UpdateReadingControls(StoredMessage[] path)
    {
        bool reset = _pageConversation != _conversationId;
        if (reset || ConversationSwitching || _loadingConversation)
        {
            StopMiddle();
            _railDestination = null;
        }
        // Streaming assistant updates leave the index and wheel position untouched.
        int count = 0;
        bool rebuild = reset;
        foreach (var row in path)
        {
            if (row.Role != StoredMessageRole.User) continue;
            if (!_rail.IsAt(count, row.Id) || !_railRows.TryGetValue(row.Id, out var prior) ||
                prior.Payload != row.Payload) rebuild = true;
            count++;
        }
        if (!rebuild && count == _rail.Count) return;
        _railRows.Clear();
        var ids = new string[count];
        int index = 0;
        foreach (var row in path)
        {
            if (row.Role != StoredMessageRole.User) continue;
            ids[index++] = row.Id;
            _railRows[row.Id] = row;
        }
        _rail.Update(ids, reset);
    }

    private void MarkReadingPosition()
    {
        if (_railRows.Count == 0 || _windowRows.Length == 0) return;
        if (_railDestination != null && _messageScrollMotion?.OwnsMotion == false) _railDestination = null;
        int at = 0;
        foreach (var i in _realizedIndices)
        {
            if (i >= _windowRows.Length) break;
            if (_messageRows.TryGetValue(_windowRows[i].Id, out var entry) &&
                entry.Control.TranslatePoint(default, MessageScroll) is { } p && p.Y <= 112) at = i;
        }
        if (!_messagePages.HasNewer && MessageScroll.Offset.Y >= MessageScroll.Extent.Height - MessageScroll.Viewport.Height - 1)
            at = _windowRows.Length - 1;
        int user = at < _turnStarts.Length ? _turnStarts[at] : -1;
        if (user >= 0) _rail.Mark(_windowRows[user].Id);
    }

    private void JumpToUser(string id)
    {
        if (!_rail.ContainsId(id) || ConversationSwitching || _loadingConversation || _branchVisual != null) return;
        StopMiddle();
        ++_edgeRequest;
        _loadingMessageEdge = false;
        _olderPageProgress?.SetActive(false);
        _newerPageProgress?.SetActive(false);
        _pageDirection = 0;
        if (_messagePages.Target(id)) RenderGraph();
        _railDestination = id;
        QueueMessageWindow();
        _messageScrollMotion?.SeekSearch(() =>
        {
            if (!_messageRows.TryGetValue(id, out var row) ||
                row.Control.TranslatePoint(default, MessageScroll) is not { } p) return null;
            return (p.Y - 96, row.Control.Bounds.Height > 0);
        }, TimeSpan.Zero);
    }

    private void StartMiddle(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _middlePointer != null || e.Source is not Visual source ||
            !(source == MessageScroll || MessageScroll.IsVisualAncestorOf(source) || source == _rail)) return;
        if (e.Pointer.Type != PointerType.Mouse ||
            e.GetCurrentPoint(MessageScroll).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed ||
            (MessageScroll.Extent.Height <= MessageScroll.Viewport.Height && !_messagePages.HasNewer && !_messagePages.HasOlder))
            return;
        SmoothScroll.Stop(MessageScroll);
        _messageScrollMotion?.ScrollbarHeld(true);
        _rail.DismissPreview();
        _middlePointer = e.Pointer;
        _middleOrigin = e.GetPosition(ChatBody);
        _middleArrow.IsVisible = false;
        _middleDistance = _middleVelocity = 0;
        _middleTime = Stopwatch.GetTimestamp();
        _middleMarker.Margin = new Thickness(_middleOrigin.X - _middleMarker.Width / 2,
            _middleOrigin.Y - _middleMarker.Height / 2, 0, 0);
        _middleLayer.IsVisible = true;
        _middleMarker.IsVisible = true;
        _middleClock.Start();
        e.Handled = true;
    }

    internal static double AutoScrollSpeed(double distance)
    {
        double d = Math.Max(0, Math.Abs(distance) - 8);
        return Math.Sign(distance) * Math.Min(4400, d * (2.5 + d * .035));
    }

    private void MiddleTick()
    {
        if (_middlePointer == null || !MessageScroll.IsEffectivelyVisible || !IsActive) { StopMiddle(); return; }
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(.05, Stopwatch.GetElapsedTime(_middleTime, now).TotalSeconds);
        _middleTime = now;
        double target = AutoScrollSpeed(_middleDistance);
        _middleVelocity += (target - _middleVelocity) * (ReducedMotion ? 1 : 1 - Math.Exp(-dt / .075));
        if (Math.Abs(_middleVelocity) < .5 && target == 0) _middleVelocity = 0;
        _pageDirection = Math.Sign(_middleVelocity);
        if (_middleVelocity == 0) return;
        var before = MessageScroll.Offset;
        double limit = Math.Max(0, MessageScroll.Extent.Height - MessageScroll.Viewport.Height);
        MessageScroll.Offset = new Vector(before.X, Math.Clamp(before.Y + _middleVelocity * dt, 0, limit));
        if (MessageScroll.Offset == before) TryPageAtEdge();
    }

    private void StopMiddle()
    {
        if (_middlePointer == null) return;
        _middlePointer = null;
        _middleClock.Stop();
        _pageDirection = 0;
        _middleLayer.IsVisible = false;
        _middleMarker.IsVisible = false;
        _messageScrollMotion?.ScrollbarHeld(false);
    }
}
