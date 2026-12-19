using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebConversationCover? _conversationCover;
    private string? _switchDestination;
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
            if (!active) ReconcileMessageRows();
            UpdateCommands(); UpdateScrollBottom();
        };
        ComposerHost.SizeChanged += (_, _) => UpdateCoverRange();
        UpdateCoverRange();
    }

    private void UpdateCoverRange() => _conversationCover?.SetRange(68, ComposerHost.Bounds.Height);

    private Task CoverConversationMutationAsync(Func<Task> mutation, Action? position = null) => _conversationCover!.RunAsync(mutation,
        () =>
        {
            if (_loadingConversation || _chatFrameTransition?.Active == true || _messageScrollMotion?.OwnsMotion == true ||
                TitleCapsule.IsTitleFading || _composerMotion?.IsEnabled == true) return false;
            position?.Invoke();
            return true;
        },
        () => JsonSerializer.Serialize(new { Extent = new[] { MessageScroll.Extent.Width, MessageScroll.Extent.Height },
            Viewport = new[] { MessageScroll.Viewport.Width, MessageScroll.Viewport.Height },
            Offset = new[] { MessageScroll.Offset.X, MessageScroll.Offset.Y },
            Composer = new[] { ComposerHost.Bounds.X, ComposerHost.Bounds.Y, ComposerHost.Bounds.Width, ComposerHost.Bounds.Height },
            Rows = MessageColumn.Children.Select(row => new[] { row.Bounds.X, row.Bounds.Y, row.Bounds.Width, row.Bounds.Height }).ToArray() }));

    private async Task OpenConversationAsync(StoredConversation conversation)
    {
        try
        {
            await CoverConversationMutationAsync(async () =>
            {
                ApplyConversationSelection(conversation);
                await ReloadAsync(recover: true);
                // Large settled messages publish their blocks across frames. Keep the
                // cover up until they finish so the reveal shows the complete thread.
                await Task.WhenAll(_markdownBodies.Where(pair =>
                    _messageRows.TryGetValue(pair.Key.Row, out var cached) &&
                    cached.Row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error)
                    .Select(pair => pair.Value.RenderCompletion));
            });
        }
        catch (Exception error) { Notice("Could not open conversation: " + error.GetType().Name); }
    }

    private async Task SwitchBranchAsync(StoredMessage row, StoredMessage anchor, string destination, DurableGraphSnapshot graph)
    {
        if (ConversationSwitching) return;
        var epoch = _selectionEpoch;
        try
        {
            await CoverConversationMutationAsync(async () =>
            {
                if (_selectionEpoch != epoch || _conversationId != row.ConversationId) return;
                _messageScrollMotion?.Release();
                _switchDestination = destination;
                _pageAnchorRoom.Height = 0;
                await _runtime.SelectBranchAsync(row.ConversationId, anchor, destination, graph.MessageSelections);
                if (_selectionEpoch != epoch) return;
                await ReloadAsync();
                await Task.WhenAll(_markdownBodies.Values.Select(view => view.RenderCompletion));
                await NextBranchLayoutAsync();
            }, position: () =>
            {
                // The selected sibling can be on a different page. Re-evaluate its content
                // position while the cover is settling, including late changes in row height.
                if (_selectionEpoch != epoch || !_messageRows.TryGetValue(destination, out var target) ||
                    target.Control.Parent != MessageColumn) return;
                double top = Math.Min(target.Control.Bounds.Top, Math.Max(0, MessageScroll.Extent.Height - MessageScroll.Viewport.Height));
                MessageScroll.Offset = new Vector(MessageScroll.Offset.X, top);
            });
        }
        catch (Exception error) { Notice("Could not switch branch: " + error.GetType().Name); }
        finally { if (_switchDestination == destination) _switchDestination = null; }
    }
}
