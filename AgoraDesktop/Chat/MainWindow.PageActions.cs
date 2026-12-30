using System.Diagnostics;
using Agora.Execution;
using Agora.Storage;
using Avalonia.VisualTree;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string ForkGeometry = "M14 4l2.29 2.29-2.88 2.88 1.42 1.42 2.88-2.88L20 10V4zm-4 0H4v6l2.29-2.29 4.71 4.7V20h2v-8.41l-5.29-5.3z";
    private const string ShareGeometry = "M18 16.08 C17.24 16.08 16.56 16.38 16.04 16.85 L8.91 12.7 C8.96 12.47 9 12.24 9 12 C9 11.76 8.96 11.53 8.91 11.3 L15.96 7.19 C16.5 7.69 17.21 8 18 8 C19.66 8 21 6.66 21 5 C21 3.34 19.66 2 18 2 C16.34 2 15 3.34 15 5 C15 5.24 15.04 5.47 15.09 5.7 L8.04 9.81 C7.5 9.31 6.79 9 6 9 C4.34 9 3 10.34 3 12 C3 13.66 4.34 15 6 15 C6.79 15 7.5 14.69 8.04 14.19 L15.16 18.35 C15.11 18.56 15.08 18.78 15.08 19 C15.08 20.61 16.39 21.92 18 21.92 C19.61 21.92 20.92 20.61 20.92 19 C20.92 17.39 19.61 16.08 18 16.08 z";
    private const string PromptGeometry = RoundedIcons.Psychology;

    private async Task PickSystemPromptAsync()
    {
        string conversation = _conversationId;
        await _promptPicker.SelectAsync(_contextActions.ReadConversationSystemPromptId(conversation),
            selected => _contextActions.SetConversationSystemPromptAsync(conversation, selected));
        RefreshContextUsage();
    }

    private void OpenPageActions()
    {
        bool ready = _graph is not null && !ConversationSwitching && !_dialogs.Submitting && !IsSubmitting(_conversationId);
        bool enabled = ready && !_graph!.Runs.Any(run => run.IsLive);
        var current = _graph?.Conversation;
        OpenMessageMenu(MoreButton,
        [
            new("ThreadSearchMenu", UiText.Get("Search"), "M15.5 14h-.79l-.28-.27A6.5 6.5 0 1 0 13.73 14.43l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z", _search.Open, ready),
            new("SystemPromptMenu", UiText.Get("System Prompt"), PromptGeometry, async () => await PickSystemPromptAsync(), !ConversationSwitching && !_dialogs.Submitting),
            .. PeerChats.SyncMenuEntries(current, !ConversationSwitching && !_dialogs.Submitting && !ComposerLocked),
            new("ForkConversationMenu", UiText.Get("Fork Conversation"), ForkGeometry, async () => await _transfers.ForkAsync(_conversationId), enabled),
            new("ShareConversationMenu", UiText.Get("Share"), ShareGeometry, async () => await _transfers.ShareAsync(_conversationId), enabled),
            new("RenameChatMenu", UiText.Get("Rename"), EditGeometry, async () => await _chatDialogs.RenameConversationAsync(current!), ready),
            new("DeleteChatMenu", PeerChats.ChatDeleteLabel(current?.Id), DeleteGeometry, async () => await _chatDialogs.DeleteConversationAsync(current!), enabled, true)
        ]);
    }

    private async Task DeleteCompactAsync(StoredMessage row)
    {
        long epoch = _selectionEpoch;
        var dialog = new MaterialPageDialog(UiText.Get("Delete compact message?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Only this compact message will be deleted."), FontSize = 13, LineHeight = 19,
            LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19, LetterSpacing = .25, IsVisible = false };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelDeleteCompact");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmDelete");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss || !dialog.Section.IsHitTestVisible || _dialogs.Current != dialog ||
                !CurrentPage(row.ConversationId, epoch)) return;
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            failure.IsVisible = false;
            confirm.Content = new MaterialCircularProgress(20, 3, ReducedMotion);
            try
            {
                // Compose deletes a Compact boundary with beginTreeMutation(scrollToTarget = false):
                // the cover still runs, but the viewport keeps its position and only waits for the
                // layout signature to stabilize.
                await CoverConversationMutationAsync(async () =>
                {
                    await _contextActions.DeleteCompactAsync(row.ConversationId, row.Id, expected: row);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    if (CurrentPage(row.ConversationId, epoch)) await ReloadAsync();
                }, CoverLayoutSample);
            }
            catch
            {
                if (_dialogs.Current != dialog) return;
                dialog.CanDismiss = true;
                if (!CurrentPage(row.ConversationId, epoch)) { dialog.Dismiss(); return; }
                cancel.IsEnabled = confirm.IsEnabled = true;
                failure.IsVisible = true;
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18,
                    FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                Avalonia.Automation.AutomationProperties.SetName(confirm, UiText.Get("Retry"));
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await _dialogs.OpenAsync(dialog, cancel);
    }

    private Control CompactRow(StoredMessage row)
    {
        var actions = MessageButton("CompactActions", UiText.Get("Compact actions"), MoreGeometry);
        var pill = new CompactPillView(row, actions, ReducedMotion);
        actions.Click += (_, e) =>
        {
            e.Handled = true;
            var displayed = pill.Row;
            long epoch = _selectionEpoch;
            bool Current() => CurrentPage(displayed.ConversationId, epoch) &&
                pill.IsAttachedToVisualTree() && pill.Row == displayed && _path?.Selected.Contains(displayed) == true;
            if (!Current()) return;
            bool idle = !CompactPillView.Running(displayed) && _graph?.Runs.Any(run => run.IsLive) == false;
            OpenMessageMenu(actions,
            [
                new("RecompactMenu", UiText.Get("Recompact"), RefreshGeometry,
                    async () => { if (Current()) await _compact.RecompactAsync(displayed, _configuration); }, idle && _configuration is not null),
                new("DeleteCompactMenu", UiText.Get("Delete"), DeleteGeometry,
                    async () => { if (Current()) await DeleteCompactAsync(displayed); }, idle, true)
            ]);
        };
        pill.Click += (_, _) =>
        {
            if (pill.IsAttachedToVisualTree() && _path?.Selected.Contains(pill.Row) == true)
                ShowCompactDetails(pill.Row);
        };
        return pill;
    }

    // A compact checkpoint that only extends the summary keeps the mounted pill, so its
    // spinner, hover and width transition survive. The web CompactPill animates only on
    // presentation or label changing, never on the same running state.
    private bool UpdateCompactTail(MessageEntrance entrance, StoredMessage row)
    {
        if (!row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            entrance.Child is not CompactPillView pill) return false;
        pill.Update(row, ReducedMotion);
        return true;
    }

    private void ShowCompactDetails(StoredMessage row)
    {
        DetailLayer.Open(UiText.Get("Context Compact"));
        DetailContent.Children.Add(new CompactDetails(row, ReducedMotion));
    }

    private void RefreshCompactDetails(StoredMessage[] path)
    {
        if (!DetailLayer.IsOpen || DetailContent.Children.FirstOrDefault() is not CompactDetails details)
            return;
        if (path.FirstOrDefault(row => row.Id == details.MessageId) is { } current) details.Update(current);
        else DetailLayer.HideDetails();
    }

    private MaterialCircularProgress _contextRing = null!;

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
        if (usage is not null) _menus.Context?.Update(usage, ReducedMotion, animate);
        else if (_menus.Context is not null) _moreMenu?.Close();
        ApplyContextRollout();
    }

    private void ApplyContextRollout()
    {
        var retained = _context.Retained;
        foreach (var (row, entrance) in _mounted.Rows.Values)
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

    private void ShowContext(object? sender, RoutedEventArgs e) =>
        _menus.ShowContext(ContextButton, () => _context.Usage ?? _contextActions.EmptyContextUsage());

    private Control? AnswerActions(StoredMessage row)
    {
        var actions = MessageActions(row);
        if (actions is null) return null;
        var sources = CitationSegments.Read(row.Payload.Element);
        if (sources.Count == 0) return actions;
        var icon = SettingsControls.Glyph(RoundedIcons.Link, 18);
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("CardInk"));
        string title = $"{sources.Count} {ToolStrings.Get(UiText.Language, "citation_sources")}";
        var summary = CitationPresenter.SourceButton(title, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { icon, new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.SemiBold } }
        });
        summary.Name = "AnswerSources";
        summary.MinHeight = 36; summary.Margin = new Thickness(-4, 8, 0, 0);
        summary.Padding = new Thickness(16, 8);
        summary.Click += (_, _) => _citations.ShowSources(sources.ToArray());
        return new StackPanel { Children = { summary, actions } };
    }
}
