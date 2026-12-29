using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool MessageCommandsEnabled(StoredMessage row) => MessageMutationAllowed(row) && _configuration is not null;

    private bool MessageMutationAllowed(StoredMessage row) => !_closingRuntime && !_windowClosed && row.ConversationId == _conversationId && !ConversationSwitching && _branchVisual is null && _graph is { } graph &&
        !graph.Runs.Any(run => run.IsLive) && !IsSubmitting(row.ConversationId);

    private Control? MessageActions(StoredMessage row)
    {
        if (_graph is not { } graph || DesktopRuntime.MessageActionAnchor(graph, row) is not { } anchor) return null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2,
            Margin = new Thickness(0, row.Role == StoredMessageRole.User ? 4 : 12, 0, 0),
            HorizontalAlignment = row.Role == StoredMessageRole.User ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (row.Role == StoredMessageRole.Model) actions.Height = 32;
        if (row.Role == StoredMessageRole.Model)
        {
            if (!string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text")))
            {
                var copy = MessageButton("CopyMessage", UiText.Get("Copy"), CopyGeometry, iconSize: 16);
                copy.Click += async (_, e) => { e.Handled = true; await CopyMessageAsync(row); };
                actions.Children.Add(copy);
            }
            var regenerate = MessageButton("RegenerateMessage", UiText.Get("Regenerate"), RefreshGeometry, iconSize: 19);
            regenerate.Tag = row.Id; regenerate.IsEnabled = MessageCommandsEnabled(row);
            regenerate.Click += async (_, e) =>
            {
                e.Handled = true;
                if (_configuration is { } configuration)
                    await RunBranchReplacementAsync(row, null, configuration);
            };
            actions.Children.Add(regenerate);
            var fork = MessageButton("ForkFromHere", UiText.Get("Fork From Here"), ForkGeometry, iconSize: 18);
            fork.Tag = row.Id; fork.IsEnabled = MessageMutationAllowed(row);
            fork.Click += async (_, e) => { e.Handled = true; await ForkConversationDialogAsync(row.Id); };
            actions.Children.Add(fork);
            var share = MessageButton("ShareRun", UiText.Get("Share"), ShareGeometry, iconSize: 16);
            share.Tag = row.Id; share.IsEnabled = MessageMutationAllowed(row);
            share.Click += async (_, e) => { e.Handled = true; await ShareConversationDialogAsync(row.Id); };
            actions.Children.Add(share);
            if (_voiceOutputAvailable && !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text")))
                actions.Children.Add(ReadAloudButton(row));
            var more = MessageButton("AssistantMessageMore", UiText.Get("Options"), MoreGeometry);
            more.Tag = row.Id;
            more.Click += (_, e) =>
            {
                e.Handled = true;
                OpenMessageMenu(more, new[]
                {
                    new WebMenuItem("MessageInfo", UiText.Get("Info"), InfoGeometry, () => ShowMessageInfo(row)),
                    new WebMenuItem("DeleteMessage", UiText.Get("Delete"), DeleteGeometry,
                        async () => await DeleteMessageAsync(row, anchor, graph), MessageMutationAllowed(row), true)
                });
            };
            actions.Children.Add(more);
        }
        var siblings = DesktopRuntime.MessageBranches(graph, anchor);
        int index = siblings.ToList().FindIndex(value => value.Id == anchor.Id);
        if (siblings.Count > 1 && index >= 0)
        {
            var selector = new WebBranchSelector(row.Id, index, siblings.Count, MessageMutationAllowed(row),
                destination => SwitchBranchAsync(row, anchor, siblings[destination].Id, graph));
            if (row.Role == StoredMessageRole.Model) selector.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(selector);
        }
        return actions.Children.Count == 0 && row.Role != StoredMessageRole.Model ? null : actions;
    }

    private async Task EditRowAsync(StoredMessage row)
    {
        if (_configuration is not { } configuration || !MessageCommandsEnabled(row)) return;
        var epoch = _selectionEpoch;
        try
        {
            var edited = await EditMessageTextAsync(row);
            if (edited is not null && CurrentPage(row.ConversationId, epoch))
                await RunBranchReplacementAsync(row, edited, configuration);
        }
        catch (Exception error)
        {
            if (CurrentPage(row.ConversationId, epoch))
                Notice(UiText.Detail(UiText.Get("Could not change message"), error.GetType().Name));
        }
    }
    private async Task CopyMessageAsync(StoredMessage row)
    {
        try { if (Clipboard is not null) await Clipboard.SetTextAsync(row.Role == StoredMessageRole.Model
            ? CitationPolicy.CopyText(StringValue(row.Payload.Element, "text") ?? "",
                CitationSegments.Read(row.Payload.Element))
            : StringValue(row.Payload.Element, "text")); }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not copy text"), error.GetType().Name)); }
    }
    private async Task DeleteMessageAsync(StoredMessage row, StoredMessage anchor, DurableGraphSnapshot graph)
    {
        if (!MessageMutationAllowed(row)) return;
        long epoch = _selectionEpoch;
        bool Current() => CurrentPage(row.ConversationId, epoch);
        bool warnsConversation = DesktopRuntime.SelectedMessages(graph).FirstOrDefault()?.Id == row.Id;
        var scope = IsSharedChat(row.ConversationId) ? _runtime.Store.NewChatSync.Pair : null;
        var dialog = new WebPageDialog(warnsConversation && scope == null ? UiText.Get("Delete Conversation?") : UiText.Get("Delete Message?"), ReducedMotion);
        var body = new TextBlock { Text = scope != null ? SharedBranchWarning() : warnsConversation
            ? UiText.Get("Deleting this message will remove the entire conversation. This action cannot be undone.")
            : UiText.Get("This message and all follow-up replies will be permanently removed."),
            FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap, FontFamily = FontFamily };
        body.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        dialog.PreferredWidth = Math.Clamp(Math.Ceiling(body.DesiredSize.Width) + 48, 480, 560);
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Name = "MessageDeleteFailure", Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19,
            LetterSpacing = .25, IsVisible = false, Margin = new Thickness(0, 16, 0, 0) };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelDeleteBranch");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmDeleteBranch");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss) return;
            if (!Current()) { dialog.Dismiss(); return; }
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            failure.IsVisible = false;
            confirm.Content = new WebCircularProgress(20, 3, ReducedMotion) { Foreground = confirm.Foreground };
            string? settlementTarget = null;
            bool removedConversation = false;
            try
            {
                if (scope != (IsSharedChat(row.ConversationId) ? _runtime.Store.NewChatSync.Pair : null))
                    throw new InvalidOperationException();
                // Compose delete: beginTreeMutation covers the chat before the transaction, the
                // dialog closes once the projection is committed, and the cover reveals only
                // after the scroll target settles.
                await CoverConversationMutationAsync(async () =>
                {
                    if (!Current() || scope != (IsSharedChat(row.ConversationId) ? _runtime.Store.NewChatSync.Pair : null))
                        throw new InvalidOperationException();
                    await _runtime.DeleteBranchAsync(row.ConversationId, anchor, graph.MessageSelections);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    if (!Current()) return;
                    await ReloadAsync();
                    if (Current() && _graph is { } remaining)
                        settlementTarget = DeleteSettlementTarget(graph, anchor, remaining);
                    else removedConversation = true;
                }, () => removedConversation ? CoverLayoutSample() : CoverTargetSample(settlementTarget));
            }
            catch
            {
                if (!Current()) { dialog.CanDismiss = true; dialog.Dismiss(); return; }
                dialog.CanDismiss = true; cancel.IsEnabled = confirm.IsEnabled = true;
                failure.IsVisible = true;
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18,
                    FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                AutomationProperties.SetName(confirm, UiText.Get("Retry"));
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
    }
    private static bool IsRealUserRow(StoredMessage row) =>
        row.Role == StoredMessageRole.User && DesktopRuntime.IsVisibleMessage(row) &&
        !row.Id.StartsWith("compact_", StringComparison.Ordinal);

    // Compose deleteSettlementTargetMessageId: deleting one USER edit branch stays at that
    // level when a sibling survives; everything else falls back to the nearest real USER
    // ancestor, then to the first real USER on the remaining selected path.
    private static string? DeleteSettlementTarget(
        DurableGraphSnapshot before, StoredMessage deletedRoot, DurableGraphSnapshot after)
    {
        var remainingPath = DesktopRuntime.SelectedMessages(after).Where(DesktopRuntime.IsVisibleMessage).ToArray();
        if (IsRealUserRow(deletedRoot) &&
            remainingPath.FirstOrDefault(row => IsRealUserRow(row) && row.ParentId == deletedRoot.ParentId) is { } sibling)
            return sibling.Id;
        string? ancestor = NearestRealUserAncestor(before, deletedRoot.Id);
        if (ancestor is not null && remainingPath.Any(row => row.Id == ancestor)) return ancestor;
        return remainingPath.FirstOrDefault(IsRealUserRow)?.Id;
    }

    private static string? NearestRealUserAncestor(DurableGraphSnapshot graph, string messageId)
    {
        var byId = new Dictionary<string, StoredMessage>(StringComparer.Ordinal);
        foreach (var row in graph.Messages) byId[row.Id] = row;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? parentId = byId.TryGetValue(messageId, out var self) ? self.ParentId : null;
        while (parentId is not null && visited.Add(parentId))
        {
            if (!byId.TryGetValue(parentId, out var parent)) return null;
            if (IsRealUserRow(parent)) return parent.Id;
            parentId = parent.ParentId;
        }
        return null;
    }

    private static Button MessageButton(string name, string label, string geometry, int size = 32, int iconSize = 18)
    {
        var button = MaterialControls.IconButton(name, label, ChatIcon(geometry, iconSize), size);
        button.Classes.Add("rowAction");
        return button;
    }
    private const string CopyGeometry = "M15 20 H5 V7 C5 6.45 4.55 6 4 6 H4 C3.45 6 3 6.45 3 7 V20 C3 21.1 3.9 22 5 22 H15 C15.55 22 16 21.55 16 21 V21 C16 20.45 15.55 20 15 20 z M20 16 V4 C20 2.9 19.1 2 18 2 H9 C7.9 2 7 2.9 7 4 V16 C7 17.1 7.9 18 9 18 H18 C19.1 18 20 17.1 20 16 z M18 16 H9 V4 H18 V16 z";
    private const string MoreGeometry = "M12 8 C13.1 8 14 7.1 14 6 C14 4.9 13.1 4 12 4 C10.9 4 10 4.9 10 6 C10 7.1 10.9 8 12 8 z M12 10 C10.9 10 10 10.9 10 12 C10 13.1 10.9 14 12 14 C13.1 14 14 13.1 14 12 C14 10.9 13.1 10 12 10 z M12 16 C10.9 16 10 16.9 10 18 C10 19.1 10.9 20 12 20 C13.1 20 14 19.1 14 18 C14 16.9 13.1 16 12 16 z";
    private const string EditGeometry = "M3 17.46 V20.5 C3 20.78 3.22 21 3.5 21 H6.54 C6.67 21 6.8 20.95 6.89 20.85 L17.81 9.94 L14.06 6.19 L3.15 17.1 C3.05 17.2 3 17.32 3 17.46 z M20.71 7.04 C21.1 6.65 21.1 6.02 20.71 5.63 L18.37 3.29 C17.98 2.9 17.35 2.9 16.96 3.29 L15.13 5.12 L18.88 8.87 L20.71 7.04 z";
    private const string RefreshGeometry = "M17.65 6.35 C16.02 4.72 13.71 3.78 11.17 4.04 C7.5 4.41 4.48 7.39 4.07 11.06 C3.52 15.91 7.27 20 12 20 C15.19 20 17.93 18.13 19.21 15.44 C19.53 14.77 19.05 14 18.31 14 C17.94 14 17.59 14.2 17.43 14.53 C16.3 16.96 13.59 18.5 10.63 17.84 C8.41 17.35 6.62 15.54 6.15 13.32 C5.31 9.44 8.26 6 12 6 C13.66 6 15.14 6.69 16.22 7.78 L14.71 9.29 C14.08 9.92 14.52 11 15.41 11 H19 C19.55 11 20 10.55 20 10 V6.41 C20 5.52 18.92 5.07 18.29 5.7 L17.65 6.35 z";
    private const string DeleteGeometry = "M6 19 C6 20.1 6.9 21 8 21 H16 C17.1 21 18 20.1 18 19 V9 C18 7.9 17.1 7 16 7 H8 C6.9 7 6 7.9 6 9 V19 z M18 4 H15.5 L14.79 3.29 C14.61 3.11 14.35 3 14.09 3 H9.91 C9.65 3 9.39 3.11 9.21 3.29 L8.5 4 H6 C5.45 4 5 4.45 5 5 C5 5.55 5.45 6 6 6 H18 C18.55 6 19 5.55 19 5 C19 4.45 18.55 4 18 4 z";
    private const string InfoGeometry = "M12 2 C6.48 2 2 6.48 2 12 C2 17.52 6.48 22 12 22 C17.52 22 22 17.52 22 12 C22 6.48 17.52 2 12 2 z M12 17 C11.45 17 11 16.55 11 16 V12 C11 11.45 11.45 11 12 11 C12.55 11 13 11.45 13 12 V16 C13 16.55 12.55 17 12 17 z M13 9 H11 L11 7 H13 V9 z";
}
