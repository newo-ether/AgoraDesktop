using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, Border> _conversationHeadings = new();
    private IReadOnlySet<string> _generatingConversations = new HashSet<string>();

    private static bool IsPinned(StoredConversation conversation) => conversation.Payload.Element.TryGetProperty("isPinned", out var pinned) &&
        pinned.ValueKind == System.Text.Json.JsonValueKind.True;

    private void RenderConversations()
    {
        var entries = new List<WebDrawerEntry>();
        string query = ConversationSearch.Text?.Trim() ?? "";
        ConversationList.PlacementEnabled = query.Length == 0 && !ReducedMotion;
        if (query.Length > 0)
        {
            SearchDrawerHistory(query);
            return;
        }
        _drawerHistoryStop?.Cancel();
        _drawerHistoryStop = null;
        var pinned = _conversations.Where(IsPinned).ToArray();
        var ordinary = _conversations.Where(value => !IsPinned(value)).ToArray();
        void Heading(string title)
        {
            if (!_conversationHeadings.TryGetValue(title, out var heading))
            {
                var text = new TextBlock { Text = title, FontSize = 14, LineHeight = 24, FontWeight = FontWeight.Medium };
                text.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
                heading = new Border { Height = 36, Padding = new Thickness(16, 8, 16, 4), Child = text };
                _conversationHeadings.Add(title, heading);
            }
            entries.Add(new("heading:" + title, 36, () => heading));
        }
        if (query.Length == 0 && pinned.Length > 0) Heading(UiText.Get("Pinned"));
        foreach (var conversation in pinned.Concat(ordinary))
        {
            if (query.Length == 0 && pinned.Length > 0 && ordinary.Length > 0 && conversation.Id == ordinary[0].Id)
                Heading(UiText.Get("Conversations"));
            var item = conversation;
            entries.Add(new(item.Id, 44, () =>
            {
                string id = item.Id;
                var row = new WebConversationRow(id,
                    () => { if (_conversations.FirstOrDefault(value => value.Id == id) is { } current) SelectConversation(current); },
                    anchor => { if (_conversations.FirstOrDefault(value => value.Id == id) is { } current) OpenConversationMenu(current, anchor); },
                    ReducedMotion);
                return row;
            }));
        }
        ConversationList.SetRows(entries);
        UpdateDrawerViewport();
        SearchEmpty.IsVisible = entries.Count == 0 && _conversationSearchExpanded;
        UpdateDrawerFade();
    }

    private void UpdateDrawerViewport()
    {
        ConversationList.SetViewport(Math.Max(0, DrawerScroll.Offset.Y - ConversationList.Bounds.Y), DrawerScroll.Viewport.Height);
        foreach (var row in ConversationList.Children.OfType<WebConversationRow>())
            if (_conversations.FirstOrDefault(value => value.Id == (string?)row.Tag) is { } conversation)
                row.Update(conversation.Title, conversation.Id == (_agentParent ?? _conversationId),
                    _generatingConversations.Contains(conversation.Id) || _agentChats.Any(child =>
                        SqliteConversationStore.AgentParent(child) == conversation.Id && _generatingConversations.Contains(child.Id)), conversation.HasUnreadGeneration,
                    _runtime.ShellConfirmation.Pending?.ConversationId == conversation.Id ? UiText.Get("Approval") :
                    _runtime.Questions.Requests.Any(q => q.ConversationId == conversation.Id) ? UiText.Get("Ask User") : null);
        UpdateDrawerSyncLabels();
        if (_moreMenu is { } menu && !menu.HasAttachedAnchor) menu.Close();
    }

    private void NavigateDrawer(object? sender, KeyEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ConversationSearch.Text) || e.Key is not (Key.Home or Key.End or Key.Up or Key.Down)) return;
        var rows = _conversations.Where(IsPinned).Concat(_conversations.Where(value => !IsPinned(value))).ToArray();
        var focused = e.Source as WebConversationRow ?? (e.Source as Visual)?.GetVisualAncestors().OfType<WebConversationRow>().FirstOrDefault();
        int current = Array.FindIndex(rows, row => row.Id == (string?)focused?.Tag);
        int target = e.Key == Key.Home ? 0 : e.Key == Key.End ? rows.Length - 1 : current + (e.Key == Key.Up ? -1 : 1);
        if (target < 0 || target >= rows.Length || !ConversationList.TryGetTop(rows[target].Id, out double top)) return;
        e.Handled = true;
        SmoothScroll.Stop(DrawerScroll);
        DrawerScroll.Offset = new Vector(0, Math.Max(0, ConversationList.Bounds.Y + top - DrawerScroll.Viewport.Height / 2 + 22));
        UpdateDrawerViewport();
        string id = rows[target].Id;
        Dispatcher.UIThread.Post(() => ConversationList.Children.OfType<WebConversationRow>()
            .FirstOrDefault(row => (string?)row.Tag == id)?.Row.Focus(NavigationMethod.Directional), DispatcherPriority.Loaded);
    }

    private readonly System.Threading.CancellationTokenSource _titleStop = new();

    private async Task GenerateDrawerTitleAsync(string id, bool automatic = false)
    {
        if (_windowClosed) return;
        try
        {
            if (_runtime.TitleNotifications) Notice(UiText.Get("Generating title…"));
            bool applied = await _runtime.GenerateChatTitleAsync(id, _titleStop.Token, automatic);
            if (!_windowClosed && _runtime.TitleNotifications) Notice(applied ? UiText.Get("Title generated") : UiText.Get("The conversation was renamed or deleted."));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_windowClosed && (!automatic || _runtime.TitleNotifications)) Notice(UiText.Detail(UiText.Get("Could not generate title"), error.GetType().Name)); }
    }

    private void OpenConversationMenu(StoredConversation conversation, Control anchor)
    {
        bool enabled = !_loadingConversation && !ConversationSwitching && !_submitting.Contains(conversation.Id);
        OpenMessageMenu(anchor,
        [
            new("PinConversation", IsPinned(conversation) ? UiText.Get("Unpin") : UiText.Get("Pin"), "M16 9V4h1V2H7v2h1v5l-2 2v2h5v9h2v-9h5v-2z",
                async () => await ChangeConversationAsync(() => _runtime.ToggleChatPinAsync(conversation.Id, IsPinned(conversation))), enabled),
            new("GenerateConversationTitle", UiText.Get("Generate Title"), "M17.65 6.35A7.95 7.95 0 0 0 12 4a8 8 0 1 0 7.93 9h-2.02A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4z",
                async () => await GenerateDrawerTitleAsync(conversation.Id), enabled),
            .. SyncMenuEntries(conversation, enabled, drawer: true),
            new("RenameConversation", UiText.Get("Rename"), EditGeometry, async () => await RenameConversationAsync(conversation), enabled),
            new("DeleteConversation", ChatDeleteLabel(conversation.Id), DeleteGeometry, async () => await DeleteConversationAsync(conversation), enabled && !_generatingConversations.Contains(conversation.Id), true)
        ]);
    }


    private async Task ChangeConversationAsync(Func<Task<bool>> change)
    {
        try
        {
            if (!await change()) Notice(UiText.Get("The conversation has changed. Try again."));
            await ReloadAsync();
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not update conversation"), error.GetType().Name)); }
    }

    private async Task RenameConversationAsync(StoredConversation conversation)
    {
        var dialog = new WebPageDialog(UiText.Get("Rename Chat"), ReducedMotion);
        var field = new MaterialTextField { Name = "ConversationRenameText", Text = conversation.Title, Height = 49, MinHeight = 0, Padding = new Thickness(16, 12), FontSize = 16, LineHeight = 23 };
        bool edited = false;
        field.TextChanging += (_, _) => edited = true;
        dialog.Section.Children.Add(field);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelConversationRename");
        var save = MaterialControls.DialogAction("Save", "SaveConversationRename");
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => dialog.Dismiss(edited ? field.Text ?? "" : null);
        field.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { dialog.Dismiss(edited ? field.Text ?? "" : null); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, field) is { } title)
            await ChangeConversationAsync(() => _runtime.RenameChatAsync(conversation, title));
    }

    private async Task DeleteConversationAsync(StoredConversation conversation)
    {
        if (await TryTrashSharedChatAsync(conversation.Id)) return;
        var dialog = new WebPageDialog(UiText.Get("Delete Chat?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Are you sure you want to delete this conversation? This action cannot be undone."), FontSize = 13,
            LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap, FontFamily = FontFamily };
        body.Measure(new Size(512, double.PositiveInfinity));
        dialog.PreferredWidth = Math.Clamp(Math.Ceiling(body.DesiredSize.Width) + 48, 480, 560);
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19, IsVisible = false, Margin = new Thickness(0, 16, 0, 0) };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelConversationDelete");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmConversationDelete");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            confirm.Content = new WebCircularProgress(20, 3, ReducedMotion) { Foreground = confirm.Foreground };
            try
            {
                if (IsSharedChat(conversation.Id)) throw new InvalidOperationException();
                bool selected = (_agentParent ?? _conversationId) == conversation.Id;
                if (selected)
                {
                    // Compose delete: beginTreeMutation(scrollToTarget = false) covers the selected
                    // chat while the delete runs; the destination selection owns the next transition.
                    await CoverConversationMutationAsync(async () =>
                    {
                        await DeleteChatAndDraftsAsync(conversation);
                        dialog.CanDismiss = true; dialog.Dismiss();
                    }, CoverLayoutSample);
                }
                else
                {
                    await DeleteChatAndDraftsAsync(conversation);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    await ReloadAsync();
                }
            }
            catch (Exception error)
            {
                failure.IsVisible = true;
                Avalonia.Automation.AutomationProperties.SetHelpText(failure, error.Message);
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                dialog.CanDismiss = true; cancel.IsEnabled = confirm.IsEnabled = true;
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
    }

    private async Task DeleteChatAndDraftsAsync(StoredConversation conversation)
    {
        if (_submitting.Contains(conversation.Id)) throw new InvalidOperationException(UiText.Get("A message is being submitted into this chat."));
        await _runtime.DeleteConversationTreeAsync(conversation);
        if ((_agentParent ?? _conversationId) == conversation.Id) SelectConversation(null);
    }
}
