using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Automation;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebConversationCover? _conversationCover;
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

    private Task CoverConversationMutationAsync(Func<Task> mutation) => _conversationCover!.RunAsync(mutation,
        () => !_loadingConversation && _chatFrameTransition?.Active != true && _messageScrollMotion?.OwnsMotion != true && !TitleCapsule.IsTitleFading && _composerMotion?.IsEnabled != true,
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
                double offset = MessageScroll.Offset.Y;
                await _runtime.SelectBranchAsync(row.ConversationId, anchor, destination, graph.MessageSelections);
                await ReloadAsync();
                await NextBranchLayoutAsync();
                // beginTreeMutation(scrollToTarget=false) keeps the reader's position, not a bottom seek.
                MessageScroll.Offset = new Avalonia.Vector(MessageScroll.Offset.X, offset);
            });
        }
        catch (Exception error) { Notice("Could not switch branch: " + error.GetType().Name); }
    }
}
