using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebConversationCover? _conversationCover;
    private string? _switchDestination;
    // The drawer can be clicked again during fade-in, before the selected ID changes.
    private string? _pendingConversationId;
    private bool ConversationSwitching => _conversationCover?.Active == true;

    private void InitializeConversationCover()
    {
        _conversationCover = new WebConversationCover(ReducedMotion) { ZIndex = 0 };
        Chat.Children.Add(_conversationCover);
        _conversationCover.Changed += () =>
        {
            bool active = ConversationSwitching;
            MessageScroll.IsEnabled = !active;
            MessageScroll.IsHitTestVisible = !active;
            AutomationProperties.SetAccessibilityView(MessageScroll, active ? AccessibilityView.Raw : AccessibilityView.Default);
            // The overlay scrollbar owns paint and input; the native bar stays hidden.
            MessageScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden;
            if (!active)
            {
                _pendingConversationId = null;
                ReconcileMessageRows();
            }
            UpdateCommands(); UpdateScrollBottom();
        };
        ComposerHost.SizeChanged += (_, _) => UpdateCoverRange();
        UpdateCoverRange();
    }

    private void UpdateCoverRange() => _conversationCover?.SetRange(68, ComposerHost.Bounds.Height);

    // Compose ChatSwitchingOverlay covers the chat while isSwitching; the reveal waits for the
    // covered layout to settle (CoveredLayoutStabilityTracker, 3 samples at 32 ms).
    private Task CoverConversationMutationAsync(Func<Task> mutation, Func<string?> sample) =>
        _conversationCover!.RunAsync(mutation, sample);

    private bool CoverChatReady() =>
        !_loadingConversation && _freshMount is null && _chatFrameTransition?.Active != true &&
        _messageScrollMotion?.OwnsMotion != true && !TitleCapsule.IsTitleFading && _composerMotion?.IsEnabled != true;

    // Compose resolveScrollTargetMessage: a MODEL branch is covered by its parent USER row.
    private string? CoverScrollTargetId(string targetMessageId)
    {
        if (_graph is not { } graph) return null;
        var message = graph.Messages.FirstOrDefault(row => row.Id == targetMessageId);
        if (message is null) return null;
        if (message.Role == StoredMessageRole.Model &&
            !message.Id.StartsWith("compact_", StringComparison.Ordinal) &&
            message.ParentId is { } parentId) return parentId;
        return message.Id;
    }

    private bool CoverRowMeasured(string id) =>
        _messageRows.TryGetValue(id, out var row) && row.Control.Parent == MessageColumn &&
        row.Control.Bounds.Height > 0;

    // Compose settleCoveredTransition(scrollToTarget = true): the requested row and its resolved
    // target must both be measured, the resolved row sits at the viewport top (offset <= 2),
    // and the signature stays equal for three 32 ms samples.
    private string? CoverTargetSample(string? targetMessageId)
    {
        if (!CoverChatReady()) return null;
        if (_graph is not { } graph) return "welcome";
        if (targetMessageId is not null && !CoverRowMeasured(targetMessageId)) return null;
        string? resolvedId = targetMessageId is null ? CoverLastUserId() : CoverScrollTargetId(targetMessageId);
        if (resolvedId is null || !CoverRowMeasured(resolvedId)) return null;
        var control = _messageRows[resolvedId].Control;
        double max = Math.Max(0, MessageScroll.Extent.Height - MessageScroll.Viewport.Height);
        double top = Math.Clamp(control.Bounds.Top, 0, max);
        if (Math.Abs(MessageScroll.Offset.Y - top) > 2)
        {
            MessageScroll.Offset = new Vector(MessageScroll.Offset.X, top);
            return null;
        }
        double requestedHeight = targetMessageId is null ? 0 : _messageRows[targetMessageId].Control.Bounds.Height;
        return string.Join('|',
            resolvedId,
            CoverNumber(MessageScroll.Offset.Y),
            CoverNumber(control.Bounds.Top),
            CoverNumber(control.Bounds.Height),
            CoverNumber(MessageScroll.Extent.Height),
            CoverNumber(MessageScroll.Viewport.Height),
            graph.Messages.Count.ToString(CultureInfo.InvariantCulture),
            targetMessageId ?? "",
            CoverNumber(requestedHeight),
            CoverVisibleRows());
    }

    // Compose settleCoveredTransition(scrollToTarget = false): keep the viewport untouched and
    // wait for the layout signature to hold still.
    private string? CoverLayoutSample()
    {
        if (!CoverChatReady()) return null;
        if (_graph is not { } graph) return "welcome";
        if (MessageScroll.Viewport.Height <= 0) return null;
        return string.Join('|',
            graph.Messages.Count.ToString(CultureInfo.InvariantCulture),
            MessageColumn.Children.Count.ToString(CultureInfo.InvariantCulture),
            CoverNumber(MessageScroll.Offset.Y),
            CoverNumber(MessageScroll.Extent.Height),
            CoverNumber(MessageScroll.Viewport.Height),
            CoverVisibleRows());
    }

    // Compose settleCoveredTransition(scrollToAbsoluteBottom = true): the bottom edge is the
    // target, so seek to max offset until it stays reached and the layout holds.
    private string? CoverBottomSample()
    {
        if (!CoverChatReady()) return null;
        if (_graph is not { } graph) return "welcome";
        double viewport = MessageScroll.Viewport.Height;
        if (viewport <= 0) return null;
        double max = Math.Max(0, MessageScroll.Extent.Height - viewport);
        if (MessageScroll.Offset.Y < max - 0.5)
        {
            MessageScroll.Offset = new Vector(MessageScroll.Offset.X, max);
            return null;
        }
        return string.Join('|',
            graph.Messages.Count.ToString(CultureInfo.InvariantCulture),
            MessageColumn.Children.Count.ToString(CultureInfo.InvariantCulture),
            CoverNumber(MessageScroll.Offset.Y),
            CoverNumber(MessageScroll.Extent.Height),
            CoverNumber(viewport),
            CoverVisibleRows());
    }

    private string? CoverLastUserId()
    {
        if (_graph is not { } graph) return null;
        return DesktopRuntime.SelectedMessages(graph)
            .LastOrDefault(row => row.Role == StoredMessageRole.User &&
                DesktopRuntime.IsVisibleMessage(row) && !row.Id.StartsWith("compact_", StringComparison.Ordinal))?.Id;
    }

    // Mirrors the visible-items part of Compose's layout signature: the rows intersecting the
    // viewport with their offsets and heights.
    private string CoverVisibleRows()
    {
        double top = MessageScroll.Offset.Y, bottom = top + MessageScroll.Viewport.Height;
        var visible = new List<string>();
        foreach (var row in MessageColumn.Children.OfType<WebMessageEntrance>())
        {
            if (row.Bounds.Bottom <= top) continue;
            if (row.Bounds.Top >= bottom) break;
            visible.Add(string.Concat(row.Tag as string ?? "", ":", CoverNumber(row.Bounds.Top), ":", CoverNumber(row.Bounds.Height)));
        }
        return visible.Count == 0 ? "none" : string.Join(',', visible);
    }

    private static string CoverNumber(double value) => value.ToString("F2", CultureInfo.InvariantCulture);

    private async Task OpenConversationAsync(StoredConversation conversation)
    {
        _pendingConversationId = conversation.Id;
        try
        {
            await CoverConversationMutationAsync(async () =>
            {
                _pendingConversationId = null;
                ApplyConversationSelection(conversation);
                await ReloadAsync(recover: true);
                // Large settled messages publish their blocks across frames. Keep the
                // cover up until they finish so the reveal shows the complete thread.
                await Task.WhenAll(_markdownBodies.Where(pair =>
                    _messageRows.TryGetValue(pair.Key.Row, out var cached) &&
                    cached.Row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error)
                    .Select(pair => pair.Value.RenderCompletion));
            }, CoverBottomSample);
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not open conversation"), error.GetType().Name)); }
    }

    private async Task SwitchBranchAsync(StoredMessage row, StoredMessage anchor, string destination, DurableGraphSnapshot graph)
    {
        if (!MessageMutationAllowed(row)) return;
        var epoch = _selectionEpoch;
        try
        {
            await CoverConversationMutationAsync(async () =>
            {
                if (!CurrentPage(row.ConversationId, epoch)) return;
                _messageScrollMotion?.Release();
                _switchDestination = destination;
                _pageAnchorRoom.Height = 0;
                await _runtime.SelectBranchAsync(row.ConversationId, anchor, destination, graph.MessageSelections);
                if (!CurrentPage(row.ConversationId, epoch)) return;
                await ReloadAsync();
                if (!CurrentPage(row.ConversationId, epoch)) return;
                await Task.WhenAll(_markdownBodies.Values.Select(view => view.RenderCompletion));
                await NextBranchLayoutAsync();
            }, () => CoverTargetSample(destination));
        }
        catch (Exception error)
        {
            if (CurrentPage(row.ConversationId, epoch))
                Notice(UiText.Detail(UiText.Get("Could not switch branch"), error.GetType().Name));
        }
        finally { if (_switchDestination == destination && epoch == _selectionEpoch) _switchDestination = null; }
    }
}
