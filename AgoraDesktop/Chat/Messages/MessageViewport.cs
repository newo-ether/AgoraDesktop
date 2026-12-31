using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// A control event reads one selection. Do not retain a graph, its message payloads,
// or the outgoing branch controls in a delayed layout continuation.
internal readonly record struct ReadingPosition(string Conversation, long Epoch, bool Loading,
    bool Switching, bool BranchActive, bool Mounting, bool Searching, string? SearchTarget,
    string? BranchTarget, string? Destination, string? CoverAnchor);

internal sealed class MessageViewport : IDisposable
{
    private readonly Window window;
    private readonly Grid Shell, ChatBody;
    private readonly StackPanel MessageColumn;
    internal IEnumerable<MessageEntrance> VisibleRows => MessageColumn.Children.OfType<MessageEntrance>();
    private readonly ScrollViewer MessageScroll;
    private readonly MessageScrollController motion;
    private readonly Func<bool> reduced;
    private readonly Func<ReadingPosition> position;
    private readonly CancellationTokenSource closing = new();
    private readonly IReadOnlyDictionary<string, (StoredMessage Row, MessageEntrance Control)> mounted;
    private readonly IReadOnlyDictionary<(string Row, int Segment), MarkdownView> markdown;
    private bool disposed;
    private bool _windowUpdateQueued;
    private double? _readingEnd;
    private (MessageEntrance Row, double Top)? _readingAnchor;
    private (Control Block, double ScreenY)? _reflowBlock;
    private readonly MessagePages _messagePages = new();
    private MessagePagePaint? _pagePaint;
    private MessagePageProgress? _olderPageProgress, _newerPageProgress;
    private long _edgeRequest;
    private bool _loadingMessageEdge;
    private int _pageDirection;
    private long _pageRevision;
    private string? _pageKey, _pageConversation, _pageNewestUser;
    private bool _changingMessagePage;

    private MessageRail _rail = null!;
    private readonly Dictionary<string, StoredMessage> _railRows = new(StringComparer.Ordinal);
    private string? _railDestination;
    private IPointer? _middlePointer;
    private Point _middleOrigin;
    private double _middleDistance, _middleVelocity;
    private long _middleTime;
    private FrameTimer _middleClock = null!;
    private readonly AutoScrollCursor _middleCursor = new();

    public MessageLayout Layout { get; }
    public MessageBatchMount Mount { get; }
    public HtmlPreviewPage Images { get; } = new();
    public bool HasNewer => _messagePages.HasNewer;
    public bool ReadingOverlayVisible => _middlePointer != null || _rail?.Preview.IsVisible == true;
    public bool Paging => _loadingMessageEdge || _changingMessagePage;
    public event Action? PageChanged;
    public event Action<StoredMessage[]>? VisibleRowsChanged;
    public event Action<string>? ReadFailed;

    public MessageViewport(Window host, MessageScrollController motion, Func<bool> reduced, Func<ReadingPosition> position,
        IReadOnlyDictionary<string, (StoredMessage Row, MessageEntrance Control)> mounted,
        IReadOnlyDictionary<(string Row, int Segment), MarkdownView> markdown)
    {
        window = host;
        this.motion = motion;
        this.reduced = reduced;
        this.position = position;
        this.mounted = mounted;
        this.markdown = markdown;
        Shell = host.FindControl<Grid>(nameof(Shell))!;
        ChatBody = host.FindControl<Grid>(nameof(ChatBody))!;
        MessageScroll = host.FindControl<ScrollViewer>(nameof(MessageScroll))!;
        MessageColumn = host.FindControl<StackPanel>(nameof(MessageColumn))!;
        Layout = new(MessageScroll, MessageColumn, mounted);
        Mount = new MessageBatchMount(MessageColumn);
        window.Closed += (_, _) => Dispose();
        InitializeMessagePages();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopMiddle();
        EndSelection();
        _pageRevision++;
        _pagePaint?.Dispose();
        closing.Cancel();
        closing.Dispose();
    }

    private void InitializeMessagePages()
    {
        InitializeReadingControls();
        InitializeMessageWindow();
        // Include the gutters outside the centered message column. Mouse movement
        // and scrolling under a stationary pointer use the same vertical range.
        double? pointerY = null;
        UserMessagePanel? hovered = null;
        void UpdateHover()
        {
            UserMessagePanel? next = null;
            if (pointerY is double y && MessageScroll.TranslatePoint(new Point(0, y), MessageColumn) is { } point)
            {
                foreach (var child in MessageColumn.Children)
                {
                    if (point.Y < child.Bounds.Top || point.Y >= child.Bounds.Bottom) continue;
                    if (child is MessageEntrance { Child: StackPanel { Children.Count: > 0 } body })
                        next = body.Children[0] as UserMessagePanel;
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
        window.Deactivated += (_, _) => { pointerY = null; UpdateHover(); };
        MessageColumn.LayoutUpdated += (_, _) => { if (pointerY.HasValue) UpdateHover(); };
        MessageScroll.ScrollChanged += (_, _) => UpdateHover();

        _pagePaint=new MessagePagePaint(ChatBody,MessageScroll);
        _olderPageProgress = new MessagePageProgress(true, reduced());
        _newerPageProgress = new MessagePageProgress(false, reduced());
        ChatBody.Children.Add(_olderPageProgress); ChatBody.Children.Add(_newerPageProgress);
        void PositionProgress()
        {
            var rows = MessageColumn.Children.OfType<MessageEntrance>().ToArray();
            if (rows.Length == 0) return;
            _olderPageProgress.Position(rows[0], ChatBody);
            _newerPageProgress.Position(rows[^1], ChatBody);
        }
        MessageColumn.LayoutUpdated += (_, _) => PositionProgress();
        MessageScroll.ScrollChanged += (_, _) => PositionProgress();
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

    public (StoredMessage[] Rows, (string Id, double Offset)? Anchor) SetPath(
        StoredMessage[] path, IReadOnlyDictionary<string, int>? costs, bool sending)
    {
        var reading = position();
        bool reset = _pageConversation != reading.Conversation;
        bool interrupt = reset || reading.Loading || reading.Switching;
        if (interrupt || reading.BranchActive) CancelPaging();
        UpdateReadingControls(path, reset, interrupt);
        string? newest = path.LastOrDefault(row => row.Role == StoredMessageRole.User)?.Id;
        bool newTurn = _pageNewestUser != null && _pageNewestUser != newest;
        _pageNewestUser = newest;
        _messagePages.Update(reading.Conversation, path, costs);
        if (newTurn && sending && newest != null) _messagePages.Target(newest, true);
        if (reading.BranchTarget != null) _messagePages.Target(reading.BranchTarget);
        if (reading.Switching && reading.Destination != null) _messagePages.Target(reading.Destination);
        var rows = _messagePages.Rows.ToArray();
        var anchor = BeginPagePresentation(rows, reading);
        _readingAnchor = null;
        _readingEnd = null;
        _reflowBlock = null;
        Images.Publish(rows);
        Layout.Reset(reading.Conversation, reading.Epoch, rows);
        return (rows, anchor);
    }

    public void Synchronize(bool restoringAnchor)
    {
        var reading = position();
        if (Layout.AnchorRoom.Parent == null) MessageColumn.Children.Add(Layout.AnchorRoom);
        var anchor = Layout.Rows.LastOrDefault(row => row.Role == StoredMessageRole.User ||
            row.Id.StartsWith("compact_", StringComparison.Ordinal));
        motion.Synchronize(reading.Conversation, anchor == null ? null : mounted[anchor.Id].Control,
            Layout.Rows.Length > 0, reading.Loading,
            reading.BranchActive || HasNewer || _changingMessagePage || restoringAnchor ||
            reading.Switching && !reading.Loading, HasNewer);
    }

    public int[]? UpdateIndices((string Id, double Offset)? pageAnchor, bool viewportOnly)
    {
        // Preserve ordinary reading on a reflow, including passes whose rows did not change.
        var indices = Layout.UpdateIndices(pageAnchor, viewportOnly, position(), _railDestination);
        if (Layout.VirtualPage && pageAnchor == null) RememberReadingAnchor(viewportOnly);
        return indices;
    }

    public void RestoreHorizontalPositions(string id, MessageEntrance row)
    {
        if (!disposed) _ = Layout.RestoreHorizontalPositionsAsync(id, row, markdown, closing.Token);
    }

    private (string Id,double Offset)? BeginPagePresentation(StoredMessage[] rows, ReadingPosition reading)
    {
        string key=_messagePages.Key;
        if (_pageKey==key) return null;
        CancelPaging();
        bool sameConversation=_pageConversation==reading.Conversation;
        _pageConversation=reading.Conversation;
        _pageKey=key; _pageDirection=0; ++_pageRevision; _changingMessagePage=false;
        Layout.AnchorRoom.Height=0;
        if (!sameConversation || reading.Loading || reading.Switching || reading.BranchActive) { _pagePaint?.Dispose(); return null; }
        var kept=rows.Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        var controls=MessageColumn.Children.OfType<MessageEntrance>().ToArray();
        var anchor=controls.FirstOrDefault(row=>kept.Contains(row.Tag as string ?? "") &&
            row.TranslatePoint(default,MessageScroll) is { } point && point.Y+row.Bounds.Height>0);
        _pagePaint?.Capture(controls,kept);
        var incoming=rows.Where(row=>!mounted.ContainsKey(row.Id)).Select(row=>row.Id).ToHashSet(StringComparer.Ordinal);
        long revision=_pageRevision;
        Dispatcher.UIThread.Post(()=>
        {
            if (revision!=_pageRevision) return;
            _pagePaint?.Enter(MessageColumn.Children.OfType<MessageEntrance>().Where(row=>incoming.Contains(row.Tag as string ?? "")));
        },DispatcherPriority.Loaded);
        return anchor is not null && anchor.TranslatePoint(default,MessageScroll) is { } offset ? (anchor.Tag as string ?? "",offset.Y) : null;
    }

    public void RestorePageAnchor((string Id, double Offset)? anchor)
    {
        if (anchor is not { } kept || motion.Pinned == true ||
            !mounted.TryGetValue(kept.Id, out var row)) return;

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
                Layout.AnchorRoom.Height = missing + Math.Max(0, MessageColumn.Bounds.Height - Layout.AnchorRoom.Bounds.Top);
                MessageScroll.UpdateLayout();
            }
            SmoothScroll.Rebase(MessageScroll, target);
            MessageScroll.UpdateLayout();
            _readingAnchor = (row.Control, row.Control.Bounds.Top);
        }
        finally { _changingMessagePage = false; }
    }

    public void CancelPaging()
    {
        ++_edgeRequest;
        _loadingMessageEdge = false;
        _pageDirection = 0;
        _olderPageProgress?.SetActive(false);
        _newerPageProgress?.SetActive(false);
    }

    public void EndSelection()
    {
        Mount.Cancel();
        CancelPaging();
        foreach (var view in markdown.Values) view.HtmlImages?.Retire();
        Images.Publish([]);
    }

    public void BeginSwitch()
    {
        CancelPaging();
        Layout.AnchorRoom.Height = 0;
    }

    private bool CanPage(ReadingPosition current) => !disposed && !_changingMessagePage &&
        !current.Switching && !current.Loading && !current.BranchActive && !current.Searching &&
        !motion.OwnsMotion && !motion.Pinned;

    private async void TryPageAtEdge()
    {
        if (disposed) return;
        if (_loadingMessageEdge)
        {
            if (_pageDirection != 0 && _pageDirection != (_olderPageProgress?.Active == true ? -1 : 1))
            {
                int next = _pageDirection;
                CancelPaging();
                _pageDirection = next;
            }
            return;
        }
        var started = position();
        if (_pageDirection == 0 || !CanPage(started)) return;
        int direction = _pageDirection;
        double remaining = MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y;
        if (!(direction < 0 && MessageScroll.Offset.Y <= 4 && _messagePages.HasOlder ||
            direction > 0 && remaining <= 4 && HasNewer)) return;
        long request = ++_edgeRequest;
        long revision = _pageRevision;
        _loadingMessageEdge = true;
        var progress = direction < 0 ? _olderPageProgress : _newerPageProgress;
        progress?.SetActive(true);
        try
        {
            await Task.WhenAll(markdown.Values.Select(view => view.RenderCompletion)).WaitAsync(closing.Token);
            await MessageLayout.NextLayoutAsync();
            if (request != _edgeRequest || revision != _pageRevision || disposed) return;
            var current = position();
            if (started.Conversation != current.Conversation || started.Epoch != current.Epoch || !CanPage(current)) return;
            if (_messagePages.Move(direction))
            {
                _pageDirection = 0;
                PageChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error)
        {
            if (request == _edgeRequest && !disposed)
                ReadFailed?.Invoke(UiText.Detail(UiText.Get("Unable to load message page"), error.GetType().Name));
        }
        finally
        {
            if (request == _edgeRequest) { _loadingMessageEdge = false; progress?.SetActive(false); }
        }
    }

    public void SeekTailPage()
    {
        CancelPaging();
        if (_messagePages.Tail()) PageChanged?.Invoke();
        motion.SeekBottom();
    }

    public void SeekMatch(string id)
    {
        CancelPaging();
        if (_messagePages.Target(id)) PageChanged?.Invoke();
        else QueueMessageWindow();
    }

    // Set both gutters before measurement. Waiting for Chat.SizeChanged would
    // wrap once with the previous left gutter and again with the correct one.
    internal void SetMessageInsets(double chatWidth, double bottom)
    {
        double rail = MessageRail.Inset;
        double left = Math.Clamp(chatWidth - MessageColumn.MaxWidth - rail, 8, rail);
        if (MessageColumn.Margin.Bottom != bottom) CaptureGeometryAnchor(false);
        MessageColumn.Margin = new Thickness(left, 140, rail, bottom);
    }

    // Keep the shell moving, but never typeset a long answer for an intermediate
    // drawer width. The narrow endpoint fits throughout both travel directions.
    private void InitializeDrawerLayout()
    {
        var chat = window.FindControl<Grid>("Chat")!;
        var drawer = window.FindControl<Border>("Drawer")!;
        void UpdateWidth()
        {
            double client = window.ClientSize.Width;
            double narrow = client - drawer.Width - MessageRail.Inset - 8;
            double chatWidth = client - chat.Margin.Left;
            bool reflows = client > 960 && narrow < MessageColumn.MaxWidth;
            bool sliding = chat.Margin.Left > 0 && chat.Margin.Left < drawer.Width;
            double target = reflows && sliding ? narrow : double.NaN;
            if (reflows && (!sliding || !MessageColumn.Width.Equals(target)))
            {
                double wrappingWidth = chat.Margin.Left > 0 ? narrow : MessageColumn.MaxWidth;
                if (Math.Abs(MessageColumn.Bounds.Width - wrappingWidth) > .5) CaptureGeometryAnchor(true);
            }
            if (!MessageColumn.Width.Equals(target)) MessageColumn.Width = target;
            SetMessageInsets(chatWidth, MessageColumn.Margin.Bottom);
        }
        chat.PropertyChanged += (_, e) => { if (e.Property == Control.MarginProperty) UpdateWidth(); };
        window.SizeChanged += (_, _) => { if (!double.IsNaN(MessageColumn.Width)) UpdateWidth(); };
    }

    private bool IdleGeometry => CanPreserveReadingAnchor && motion.IdleHistory && !Paging &&
        position() is { Searching: false, Mounting: false };

    private void CaptureGeometryAnchor(bool reflow)
    {
        if (_reflowBlock != null || !IdleGeometry) return;
        if (MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y <= .5)
        {
            _readingAnchor = null;
            _readingEnd = MessageScroll.Offset.Y;
            return;
        }
        if (!reflow) return;
        double center = MessageScroll.Viewport.Height * .4;
        foreach (var view in markdown.Values)
        {
            if (!view.IsEffectivelyVisible || view.TranslatePoint(default, MessageScroll) is not { } origin ||
                center < origin.Y || center >= origin.Y + view.Bounds.Height) continue;
            // A single row can span hundreds of screens. Retain its nearest
            // preceding block, not just the top of the message.
            var block = view.Children.LastOrDefault(child => child.Bounds.Top <= center - origin.Y);
            if (block == null) continue;
            _reflowBlock = (block, origin.Y + block.Bounds.Top);
            break;
        }
    }

    private void InitializeMessageWindow()
    {
        InitializeDrawerLayout();
        MessageScroll.ScrollChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, MessageScroll)) QueueMessageWindow();
        };
        // ScrollChanged is delivered after layout. Retire the old reading row
        // before a pending reflow can apply its delta to an explicit end jump.
        MessageScroll.PropertyChanged += (_, change) =>
        {
            if (change.Property != ScrollViewer.OffsetProperty || (_readingAnchor == null && _reflowBlock == null)) return;
            double y = MessageScroll.Offset.Y;
            if (y > change.GetOldValue<Vector>().Y &&
                MessageScroll.Extent.Height - MessageScroll.Viewport.Height - y <= .5 &&
                CanPreserveReadingAnchor)
            {
                _readingAnchor = null;
                _reflowBlock = null;
                _readingEnd = y;
            }
        };
        MessageScroll.SizeChanged += (_, _) => QueueMessageWindow();
        MessageColumn.LayoutUpdated += (_, _) =>
        {
            if (_reflowBlock is { } saved)
            {
                _reflowBlock = null;
                if (IdleGeometry && MessageColumn.IsVisualAncestorOf(saved.Block) &&
                    saved.Block.TranslatePoint(default, MessageScroll) is { } point)
                {
                    _readingAnchor = null;
                    // ScrollViewer may already have clamped the old offset to a shorter extent.
                    double shift = point.Y - saved.ScreenY;
                    if (Math.Abs(shift) > .1) SmoothScroll.Rebase(MessageScroll, MessageScroll.Offset.Y + shift);
                    QueueMessageWindow();
                }
            }
            if (_readingEnd is { } end)
            {
                double bottom = MessageScroll.Extent.Height - MessageScroll.Viewport.Height;
                if (!CanPreserveReadingAnchor || (!Layout.VirtualPage && !IdleGeometry) ||
                    MessageScroll.Offset.Y < Math.Min(end, bottom) - .5)
                    _readingEnd = null;
                else if (Math.Abs(bottom - end) > .1)
                {
                    _readingEnd = bottom;
                    MessageScroll.Offset = new Vector(MessageScroll.Offset.X, bottom);
                }
                if (!Layout.VirtualPage) _readingEnd = null;
            }
            if (_readingAnchor is not { } anchor) return;
            double delta = anchor.Row.Bounds.Top - anchor.Top;
            if (Math.Abs(delta) < .1) return;
            if (!CanPreserveReadingAnchor || anchor.Row.Parent != MessageColumn)
            {
                _readingAnchor = null;
                return;
            }
            _readingAnchor = (anchor.Row, anchor.Row.Bounds.Top);
            // Reflow and delayed Markdown measurement above the viewport change row
            // origins. Shift by the difference, preserving simultaneous wheel deltas.
            SmoothScroll.Rebase(MessageScroll, MessageScroll.Offset.Y + delta);
            QueueMessageWindow();
        };
    }

    public void QueueMessageWindow()
    {
        if (!Layout.VirtualPage || _windowUpdateQueued || disposed) return;
        _windowUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _windowUpdateQueued = false;
            if (disposed || !Layout.VirtualPage || _changingMessagePage) return;
            var current = position();
            if (Layout.Conversation == current.Conversation && !current.BranchActive && !current.Mounting)
                VisibleRowsChanged?.Invoke(Layout.Rows);
        }, DispatcherPriority.Loaded);
    }

    private bool CanPreserveReadingAnchor => !disposed && !_changingMessagePage &&
        position() is { Switching: false, Loading: false, BranchActive: false } &&
        !motion.OwnsMotion && !motion.Pinned && MessageScroll.Offset.Y > 0;

    public void RememberReadingAnchor(bool preserveEnd = true)
    {
        _readingAnchor = null;
        _readingEnd = null;
        if (Layout.VirtualPage && CanPreserveReadingAnchor)
        {
            if (MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y <= .5)
            {
                // Only viewport recycling can retain the end. Live updates defer to tail-follow.
                if (preserveEnd) _readingEnd = MessageScroll.Offset.Y;
                return;
            }
            double center = MessageScroll.Offset.Y - MessageColumn.Margin.Top + MessageScroll.Viewport.Height * .4;
            foreach (var reader in MessageColumn.Children.OfType<MessageEntrance>())
            {
                if (reader.Bounds.Bottom <= center || reader.Bounds.Top > center) continue;
                _readingAnchor = (reader, reader.Bounds.Top);
                break;
            }
        }
    }

    private void InitializeReadingControls()
    {
        _rail = new MessageRail(JumpToUser, id =>
        {
            if (!_railRows.TryGetValue(id, out var row)) return "";
            string? text = row.Payload.Element.TryGetProperty("text", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
            return string.IsNullOrWhiteSpace(text) ? UiText.Get("Attach File") : text;
        }, reduced);
        ChatBody.Children.Add(_rail);
        ChatBody.Children.Add(_rail.Preview);

        Shell.Children.Add(_middleCursor);
        _middleClock = new FrameTimer(MessageScroll, MiddleTick);
        MessageScroll.ScrollChanged += (_, _) => MarkReadingPosition();
        MessageColumn.LayoutUpdated += (_, _) => MarkReadingPosition();
        // Mouse capture is released by the platform on button-up. The mode
        // belongs to the window until the next press, including outside the chat.
        window.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (_middlePointer == null) return;
            StopMiddle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        ChatBody.AddHandler(InputElement.PointerPressedEvent, StartMiddle, RoutingStrategies.Tunnel);
        window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (_middlePointer != e.Pointer) return;
            Point p = e.GetPosition(ChatBody);
            _middleDistance = p.Y - _middleOrigin.Y;
            _middleCursor.ShowDirection(Math.Sign(AutoScrollSpeed(_middleDistance)));
        }, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (_middlePointer == e.Pointer && e.Pointer.Captured == _middleCursor)
                e.Pointer.Capture(null);
        }, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (_middlePointer == null || e.Key != Key.Escape) return;
            StopMiddle();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        window.Deactivated += (_, _) => StopMiddle();
    }

    private void UpdateReadingControls(StoredMessage[] path, bool reset, bool interrupt)
    {
        if (interrupt)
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
        if (_railRows.Count == 0) return;
        if (_railDestination != null && !motion.OwnsMotion) _railDestination = null;
        if (Layout.ReadingTurn(HasNewer) is { } user) _rail.Mark(user);
    }

    private void JumpToUser(string id)
    {
        if (disposed || !_rail.ContainsId(id) || position() is not { Switching: false, Loading: false, BranchActive: false }) return;
        StopMiddle();
        CancelPaging();
        if (_messagePages.Target(id)) PageChanged?.Invoke();
        _railDestination = id;
        QueueMessageWindow();
        motion.SeekSearch(() =>
        {
            if (!mounted.TryGetValue(id, out var row) ||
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
        motion.ScrollbarHeld(true);
        _rail.DismissPreview();
        _middlePointer = e.Pointer;
        _middleOrigin = e.GetPosition(ChatBody);
        _middleDistance = _middleVelocity = 0;
        _middleTime = Stopwatch.GetTimestamp();
        _middleCursor.ShowDirection(0);
        // Replace implicit capture on the pressed link or selectable text while held.
        e.Pointer.Capture(_middleCursor);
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
        if (_middlePointer == null || !MessageScroll.IsEffectivelyVisible || !window.IsActive) { StopMiddle(); return; }
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(.05, Stopwatch.GetElapsedTime(_middleTime, now).TotalSeconds);
        _middleTime = now;
        double target = AutoScrollSpeed(_middleDistance);
        _middleVelocity += (target - _middleVelocity) * (reduced() ? 1 : 1 - Math.Exp(-dt / .075));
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
        if (_middlePointer.Captured == _middleCursor) _middlePointer.Capture(null);
        _middlePointer = null;
        _middleClock.Stop();
        _pageDirection = 0;
        _middleCursor.Reset();
        motion.ScrollbarHeld(false);
    }
}
