using System;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private MaterialCircularProgress _contextRing = null!;
    private ContextUsageMenu? _contextMenuBody;

    private void InitializeContextPresentation()
    {
        _contextRing = new MaterialCircularProgress(20, 2.5, ReducedMotion);
        _contextRing.Bind(MaterialCircularProgress.TrackProperty, this.GetResourceObservable("Selection"));
        _contextRing.UpdateValue(0, true, false);
        ContextButton.Content = _contextRing;
    }

    private void RefreshContextUsage() =>
        _ = _context.RefreshAsync(_configuration, _graph, Environment.TickCount64);

    private void UpdateChatTitle()
    {
        var conversation = _graph?.Conversation ?? _catalog.Find(_conversationId);
        var usage = _context.Usage;
        string title = conversation?.Title?.Trim() ?? "";
        string? subtitle = title.Length > 0 && usage is { EstimatedTokens: > 0 } ? UiText.ContextLabel(usage) : null;
        TitleCapsule.Update(conversation?.Id, title, subtitle, ReducedMotion);
    }

    private void ApplyContextUsage(bool animate)
    {
        var usage = _context.Usage;
        UpdateChatTitle();
        _contextRing.UpdateValue(usage?.Fraction ?? 0, ReducedMotion, animate);
        _contextRing.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable(usage?.OverCompactThreshold == true ? "Error" : "Primary"));
        AutomationProperties.SetName(ContextButton, usage is null ? UiText.Get("Context") : UiText.Detail(UiText.Get("Context"), UiText.ContextLabel(usage)));
        if (usage is not null) _contextMenuBody?.Update(usage, ReducedMotion, animate);
        else if (_contextMenuBody is not null) _moreMenu?.Close();
        ApplyContextRollout();
    }

    private void ApplyContextRollout()
    {
        var retained = _context.Retained;
        foreach (var (row, entrance) in _messageRows.Values)
        {
            if (entrance.Child is not { } content) continue;
            bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending
                or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            var targets = row.Role == StoredMessageRole.User && !row.Id.StartsWith("compact_", StringComparison.Ordinal)
                ? content.GetLogicalDescendants().OfType<Control>().Where(control => control.Name is "UserBubble" or "MessageActionsHost")
                : new[] { content };
            foreach (var target in targets)
            {
                if (ReducedMotion) target.Transitions = null;
                else target.Transitions ??= new Transitions { new DoubleTransition { Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(240), Easing = MotionClock.Standard } };
                target.Opacity = !live && retained != null && !retained.Contains(row.Id) ? .38 : 1;
            }
        }
    }

    private void ShowContext(object? sender, RoutedEventArgs e)
    {
        if (_pageDialog is not null || _moreMenu is not null) return;
        // No priced model yet: still open the menu with a zero-usage projection.
        _contextMenuBody = new ContextUsageMenu(_context.Usage ?? _runtime.EmptyContextUsage(), ReducedMotion);
        var menu = new MaterialMoreMenu(ContextButton, [], ReducedMotion, _ =>
        {
            if (_contextMenuBody is null || _moreMenu is not { } current) return;
            Shell.Children.Remove(current); _moreMenu = null; _contextMenuBody = null;
            UpdateOverlayInput();
            ContextButton.Focus();
        }, above: true, content: _contextMenuBody);
        _moreMenu = menu; menu.ZIndex = 30;
        UpdateOverlayInput();
        Grid.SetRow(menu, 1);
        Shell.Children.Add(menu);
        // An informational menu has no menuitems; focus the retained layer for Escape/Tab ownership.
        menu.Focusable = true;
        Dispatcher.UIThread.Post(() => menu.Focus(), DispatcherPriority.Loaded);
    }
}
