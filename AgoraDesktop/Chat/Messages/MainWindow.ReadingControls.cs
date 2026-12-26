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
    private double _middleDistance;
    private bool _middleDragged, _middleHeld;
    private long _middleTime;
    private FrameTimer _middleClock = null!;
    private readonly Border _middleMarker = new()
    {
        Name = "AutoScrollOrigin", Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
        IsHitTestVisible = false, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top, BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = "↕", FontSize = 19, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center }
    };

    private void InitializeReadingControls()
    {
        _rail = new MessageRail(JumpToUser, id =>
        {
            if (!_railRows.TryGetValue(id, out var row)) return "";
            string text = StringValue(row.Payload.Element, "text");
            return text.Length == 0 ? UiText.Get("Attach File") :
                (text.Length <= 90 ? text : text[..89] + "…").ReplaceLineEndings(" ");
        });
        ChatBody.Children.Add(_rail);
        _middleMarker.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        _middleMarker.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Muted"));
        ChatBody.Children.Add(_middleMarker);
        _middleClock = new FrameTimer(MessageScroll, MiddleTick);
        MessageScroll.ScrollChanged += (_, _) => MarkReadingPosition();
        MessageColumn.LayoutUpdated += (_, _) => MarkReadingPosition();
        MessageScroll.AddHandler(PointerPressedEvent, StartMiddle, RoutingStrategies.Tunnel);
        MessageScroll.PointerMoved += (_, e) =>
        {
            if (_middlePointer != e.Pointer) return;
            _middleDistance = e.GetPosition(MessageScroll).Y - _middleOrigin.Y;
            _middleDragged |= _middleHeld && Math.Abs(_middleDistance) > 8;
        };
        MessageScroll.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_middlePointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Middle) return;
            _middleHeld = false;
            if (_middleDragged) StopMiddle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        MessageScroll.PointerCaptureLost += (_, e) => { if (_middlePointer == e.Pointer) StopMiddle(); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (_middlePointer == null) return;
            StopMiddle();
            if (e.Key == Key.Escape) e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        AddHandler(PointerWheelChangedEvent, (_, _) => StopMiddle(), RoutingStrategies.Tunnel, true);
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
            if (!_rail.IsAt(count, row.Id)) rebuild = true;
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
        if (_middlePointer != null) { StopMiddle(); e.Handled = true; return; }
        if (e.Pointer.Type != PointerType.Mouse ||
            e.GetCurrentPoint(MessageScroll).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed ||
            (MessageScroll.Extent.Height <= MessageScroll.Viewport.Height && !_messagePages.HasNewer && !_messagePages.HasOlder))
            return;
        SmoothScroll.Stop(MessageScroll);
        _messageScrollMotion?.ScrollbarHeld(true);
        _middlePointer = e.Pointer;
        _middleOrigin = e.GetPosition(MessageScroll);
        _middleDragged = false;
        _middleHeld = true;
        _middleDistance = 0;
        _middleTime = Stopwatch.GetTimestamp();
        _middleMarker.Margin = new Thickness(_middleOrigin.X - 15, _middleOrigin.Y - 15, 0, 0);
        _middleMarker.IsVisible = true;
        e.Pointer.Capture(MessageScroll);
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
        double speed = AutoScrollSpeed(_middleDistance);
        _pageDirection = Math.Sign(speed);
        if (speed == 0) return;
        var before = MessageScroll.Offset;
        double limit = Math.Max(0, MessageScroll.Extent.Height - MessageScroll.Viewport.Height);
        MessageScroll.Offset = new Vector(before.X, Math.Clamp(before.Y + speed * dt, 0, limit));
        if (MessageScroll.Offset == before) TryPageAtEdge();
    }

    private void StopMiddle()
    {
        if (_middlePointer is not { } pointer) return;
        _middlePointer = null;
        _middleClock.Stop();
        _pageDirection = 0;
        _middleMarker.IsVisible = false;
        if (pointer.Captured == MessageScroll) pointer.Capture(null);
        _messageScrollMotion?.ScrollbarHeld(false);
    }
}
