using System;
using System.Linq;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly WebMessagePages _messagePages = new();
    private WebMessagePagePaint? _pagePaint;
    private WebMessagePageProgress? _olderPageProgress, _newerPageProgress;
    private long _edgeRequest;
    private bool _loadingMessageEdge;
    private readonly Border _pageAnchorRoom = new() { Height=0,IsHitTestVisible=false };
    private int _pageDirection;
    private long _pageRevision;
    private string? _pageKey, _pageConversation, _pageNewestUser;
    private bool _changingMessagePage;

    private void InitializeMessagePages()
    {
        InitializeReadingControls();
        InitializeMessageWindow();
        // Include the gutters outside the centered message column. Mouse movement
        // and scrolling under a stationary pointer use the same vertical range.
        double? pointerY = null;
        WebUserMessage? hovered = null;
        void UpdateHover()
        {
            WebUserMessage? next = null;
            if (pointerY is double y && MessageScroll.TranslatePoint(new Point(0, y), MessageColumn) is { } point)
            {
                foreach (var child in MessageColumn.Children)
                {
                    if (point.Y < child.Bounds.Top || point.Y >= child.Bounds.Bottom) continue;
                    if (child is WebMessageEntrance { Child: StackPanel { Children.Count: > 0 } body })
                        next = body.Children[0] as WebUserMessage;
                    break;
                }
            }
            if (next == hovered) return;
            hovered?.Classes.Remove("rowHover");
            hovered = next;
            hovered?.Classes.Add("rowHover");
        }
        MessageScroll.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer.Type == PointerType.Touch) return;
            pointerY = e.GetPosition(MessageScroll).Y;
            UpdateHover();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        MessageScroll.PointerExited += (_, e) =>
        {
            double y = e.GetPosition(MessageScroll).Y;
            if (y >= 0 && y < MessageScroll.Bounds.Height) return;
            pointerY = null; UpdateHover();
        };
        Deactivated += (_, _) => { pointerY = null; UpdateHover(); };
        MessageColumn.LayoutUpdated += (_, _) => { if (pointerY.HasValue) UpdateHover(); };
        MessageScroll.ScrollChanged += (_, _) => UpdateHover();

        _pagePaint=new WebMessagePagePaint(ChatBody,MessageScroll);
        _olderPageProgress = new WebMessagePageProgress(true, ReducedMotion);
        _newerPageProgress = new WebMessagePageProgress(false, ReducedMotion);
        ChatBody.Children.Add(_olderPageProgress); ChatBody.Children.Add(_newerPageProgress);
        void PositionProgress()
        {
            var rows = MessageColumn.Children.OfType<WebMessageEntrance>().ToArray();
            if (rows.Length == 0) return;
            _olderPageProgress.Position(rows[0], ChatBody);
            _newerPageProgress.Position(rows[^1], ChatBody);
        }
        MessageColumn.LayoutUpdated += (_, _) => PositionProgress();
        MessageScroll.ScrollChanged += (_, _) => PositionProgress();
        Closed+=(_,_)=>_pagePaint.Dispose();
        MessageScroll.AddHandler(InputElement.PointerWheelChangedEvent,(_,e)=>
        {
            if (!SmoothScroll.OwnsVerticalWheel(MessageScroll, e)) return;
            _pageDirection=-Math.Sign(e.Delta.Y); TryPageAtEdge();
        },RoutingStrategies.Bubble,true);
        MessageScroll.AddHandler(InputElement.KeyDownEvent,(_,e)=>
        {
            if (e.Source is TextBox) return;
            _pageDirection=e.Key switch { Key.Up or Key.PageUp or Key.Home=>-1,
                Key.Down or Key.PageDown or Key.End=>1, Key.Space=>e.KeyModifiers.HasFlag(KeyModifiers.Shift)?-1:1,_=>0 };
            TryPageAtEdge();
        },RoutingStrategies.Bubble,true);
        MessageScroll.ScrollChanged+=(_,_)=>TryPageAtEdge();
    }

    private StoredMessage[] SelectMessagePage(StoredMessage[] rows)
    {
        if (_pageConversation != _conversationId || _loadingConversation || ConversationSwitching)
        {
            ++_edgeRequest; _loadingMessageEdge = false;
            _olderPageProgress?.SetActive(false); _newerPageProgress?.SetActive(false);
        }
        UpdateReadingControls(rows);
        string? newest=rows.LastOrDefault(row=>row.Role==StoredMessageRole.User)?.Id;
        bool newTurn=_pageNewestUser is not null && _pageNewestUser!=newest;
        _pageNewestUser=newest;
        _messagePages.Update(_conversationId,rows,_graphCosts);
        if (newTurn && _composerSends.IsEntering(_conversationId) && newest is not null) _messagePages.Target(newest,true);
        if (_branchVisual?.TargetUser is { } target) _messagePages.Target(target);
        if (ConversationSwitching && _switchDestination is { } destination) _messagePages.Target(destination);
        return _messagePages.Rows.ToArray();
    }

    private (string Id,double Offset)? BeginPagePresentation(StoredMessage[] rows)
    {
        string key=_messagePages.Key;
        if (_pageKey==key) return null;
        bool sameConversation=_pageConversation==_conversationId;
        _pageConversation=_conversationId;
        _pageKey=key; _pageDirection=0; ++_pageRevision; _changingMessagePage=false;
        _pageAnchorRoom.Height=0;
        if (!sameConversation || _loadingConversation || ConversationSwitching || _branchVisual is not null) { _pagePaint?.Dispose(); return null; }
        var kept=rows.Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        var controls=MessageColumn.Children.OfType<WebMessageEntrance>().ToArray();
        var anchor=controls.FirstOrDefault(row=>kept.Contains(row.Tag as string ?? "") &&
            row.TranslatePoint(default,MessageScroll) is { } point && point.Y+row.Bounds.Height>0);
        _pagePaint?.Capture(controls,kept);
        var incoming=rows.Where(row=>!_messageRows.ContainsKey(row.Id)).Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        long revision=_pageRevision;
        Dispatcher.UIThread.Post(()=>
        {
            if (revision!=_pageRevision) return;
            _pagePaint?.Enter(MessageColumn.Children.OfType<WebMessageEntrance>().Where(row=>incoming.Contains(row.Tag as string ?? "")));
        },DispatcherPriority.Loaded);
        return anchor is not null && anchor.TranslatePoint(default,MessageScroll) is { } offset ? (anchor.Tag as string ?? "",offset.Y) : null;
    }

    private void RestorePageAnchor((string Id, double Offset)? anchor)
    {
        if (anchor is not { } kept || _messageScrollMotion?.Pinned == true ||
            !_messageRows.TryGetValue(kept.Id, out var row)) return;

        // Lay out the new spacers and restore the retained row in the same frame.
        // Markdown can finish later. Track its height deltas without rewinding input.
        _changingMessagePage = true;
        try
        {
            MessageScroll.UpdateLayout();
            if (row.Control.TranslatePoint(default, MessageScroll) is not { } point) return;
            double target = Math.Max(0, MessageScroll.Offset.Y + point.Y - kept.Offset);
            double missing = target - Math.Max(0, MessageScroll.Extent.Height - MessageScroll.Viewport.Height);
            if (missing > 0)
            {
                _pageAnchorRoom.Height = missing + Math.Max(0, MessageColumn.Bounds.Height - _pageAnchorRoom.Bounds.Top);
                MessageScroll.UpdateLayout();
            }
            SmoothScroll.Rebase(MessageScroll, target);
            MessageScroll.UpdateLayout();
            _readingAnchor = (row.Control, row.Control.Bounds.Top);
        }
        finally { _changingMessagePage = false; }
    }

    private async void TryPageAtEdge()
    {
        if (_loadingMessageEdge)
        {
            if (_pageDirection != 0 && _pageDirection != (_olderPageProgress?.Active == true ? -1 : 1))
            {
                ++_edgeRequest; _loadingMessageEdge = false;
                _olderPageProgress?.SetActive(false); _newerPageProgress?.SetActive(false);
            }
            return;
        }
        if (_changingMessagePage || _pageDirection==0 || ConversationSwitching || _branchVisual is not null ||
            _messageScrollMotion?.OwnsMotion==true || _messageScrollMotion?.Pinned==true ||
            !string.IsNullOrWhiteSpace(_threadSearch?.Field.Text)) return;
        double remaining=MessageScroll.Extent.Height-MessageScroll.Viewport.Height-MessageScroll.Offset.Y;
        int direction = _pageDirection;
        if (!(direction < 0 && MessageScroll.Offset.Y <= 4 && _messagePages.HasOlder || direction > 0 && remaining <= 4 && _messagePages.HasNewer)) return;
        long request = ++_edgeRequest;
        string conversation = _conversationId;
        _loadingMessageEdge = true;
        var progress = direction < 0 ? _olderPageProgress : _newerPageProgress;
        progress?.SetActive(true);
        try
        {
            await System.Threading.Tasks.Task.WhenAll(_markdownBodies.Values.Select(view => view.RenderCompletion));
            await NextBranchLayoutAsync();
            if (request != _edgeRequest || conversation != _conversationId || ConversationSwitching || _windowClosed) return;
            if (_messagePages.Move(direction)) { _pageDirection = 0; RenderGraph(); }
        }
        catch (Exception error)
        {
            if (request == _edgeRequest && !_windowClosed) Notice(UiText.Detail(UiText.Get("Unable to load message page"), error.GetType().Name));
        }
        finally
        {
            if (request == _edgeRequest) { _loadingMessageEdge = false; progress?.SetActive(false); }
        }
    }

    private void SeekTailPage()
    {
        if (_messagePages.Tail()) RenderGraph();
        _messageScrollMotion?.SeekBottom();
    }
}
