using System.Threading;
using Avalonia.Controls.Documents;
using System.Diagnostics;
using System.Text;
using Avalonia.Automation;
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

    private static bool IsPinned(StoredConversation conversation) => conversation.Payload.Element.TryGetProperty("isPinned", out var pinned) &&
        pinned.ValueKind == System.Text.Json.JsonValueKind.True;

    private void RenderConversations()
    {
        var entries = new List<DrawerListEntry>();
        string query = ConversationSearch.Text?.Trim() ?? "";
        ConversationList.PlacementEnabled = query.Length == 0 && !ReducedMotion;
        if (query.Length > 0)
        {
            SearchDrawerHistory(query);
            return;
        }
        _drawerHistoryStop?.Cancel();
        _drawerHistoryStop = null;
        var pinned = _catalog.Chats.Where(IsPinned).ToArray();
        var ordinary = _catalog.Chats.Where(value => !IsPinned(value)).ToArray();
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
                var row = new ConversationRow(id,
                    () => { if (_catalog.Find(id) is { } current) SelectConversation(current); },
                    anchor => { if (_catalog.Find(id) is { } current) OpenConversationMenu(current, anchor); },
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
        foreach (var row in ConversationList.Children.OfType<ConversationRow>())
            if (_catalog.Find(row.Tag as string) is { } conversation)
                row.Update(conversation.Title, conversation.Id == (_capsules.AgentParent ?? _conversationId),
                    _catalog.FamilyActive(conversation.Id), conversation.HasUnreadGeneration,
                    _runtime.ShellConfirmation.Pending?.ConversationId == conversation.Id ? UiText.Get("Approval") :
                    _runtime.Questions.Requests.Any(q => q.ConversationId == conversation.Id) ? UiText.Get("Ask User") : null);
        UpdateDrawerSyncLabels();
        if (_moreMenu is { } menu && !menu.HasAttachedAnchor) menu.Close();
    }

    private void NavigateDrawer(object? sender, KeyEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ConversationSearch.Text) || e.Key is not (Key.Home or Key.End or Key.Up or Key.Down)) return;
        var rows = _catalog.Chats.Where(IsPinned).Concat(_catalog.Chats.Where(value => !IsPinned(value))).ToArray();
        var focused = e.Source as ConversationRow ?? (e.Source as Visual)?.GetVisualAncestors().OfType<ConversationRow>().FirstOrDefault();
        int current = Array.FindIndex(rows, row => row.Id == (string?)focused?.Tag);
        int target = e.Key == Key.Home ? 0 : e.Key == Key.End ? rows.Length - 1 : current + (e.Key == Key.Up ? -1 : 1);
        if (target < 0 || target >= rows.Length || !ConversationList.TryGetTop(rows[target].Id, out double top)) return;
        e.Handled = true;
        SmoothScroll.Stop(DrawerScroll);
        DrawerScroll.Offset = new Vector(0, Math.Max(0, ConversationList.Bounds.Y + top - DrawerScroll.Viewport.Height / 2 + 22));
        UpdateDrawerViewport();
        string id = rows[target].Id;
        Dispatcher.UIThread.Post(() => ConversationList.Children.OfType<ConversationRow>()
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
        bool enabled = !_loadingConversation && !ConversationSwitching && !IsSubmitting(conversation.Id);
        OpenMessageMenu(anchor,
        [
            new("PinConversation", IsPinned(conversation) ? UiText.Get("Unpin") : UiText.Get("Pin"), "M16 9V4h1V2H7v2h1v5l-2 2v2h5v9h2v-9h5v-2z",
                async () => await ChangeConversationAsync(() => _runtime.ToggleChatPinAsync(conversation.Id, IsPinned(conversation))), enabled),
            new("GenerateConversationTitle", UiText.Get("Generate Title"), "M17.65 6.35A7.95 7.95 0 0 0 12 4a8 8 0 1 0 7.93 9h-2.02A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4z",
                async () => await GenerateDrawerTitleAsync(conversation.Id), enabled),
            .. PeerChats.SyncMenuEntries(conversation, enabled, drawer: true),
            new("RenameConversation", UiText.Get("Rename"), EditGeometry, async () => await RenameConversationAsync(conversation), enabled),
            new("DeleteConversation", PeerChats.ChatDeleteLabel(conversation.Id), DeleteGeometry, async () => await DeleteConversationAsync(conversation), enabled && !_catalog.Generating.Contains(conversation.Id), true)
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
        var dialog = new MaterialPageDialog(UiText.Get("Rename Chat"), ReducedMotion);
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
        if (await PeerChats.TryTrashSharedChatAsync(conversation.Id)) return;
        var dialog = new MaterialPageDialog(UiText.Get("Delete Chat?"), ReducedMotion);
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
            confirm.Content = new MaterialCircularProgress(20, 3, ReducedMotion) { Foreground = confirm.Foreground };
            try
            {
                if (PeerChats.IsSharedChat(conversation.Id)) throw new InvalidOperationException();
                bool selected = (_capsules.AgentParent ?? _conversationId) == conversation.Id;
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
        if (IsSubmitting(conversation.Id)) throw new InvalidOperationException(UiText.Get("A message is being submitted into this chat."));
        await _runtime.DeleteConversationTreeAsync(conversation);
        if ((_capsules.AgentParent ?? _conversationId) == conversation.Id) SelectConversation(null);
    }

    private CancellationTokenSource? _drawerHistoryStop;
    private long _drawerHistoryRevision;

    private async void SearchDrawerHistory(string query)
    {
        long revision = ++_drawerHistoryRevision;
        _drawerHistoryStop?.Cancel();
        using var stop = _drawerHistoryStop = new CancellationTokenSource();
        SearchEmpty.IsVisible = false;
        try
        {
            await Task.Delay(200, stop.Token);
            var hits = await Task.Run(() => _runtime.SearchDrawerMessages(query, stop.Token), stop.Token);
            if (stop.IsCancellationRequested || _windowClosed || ConversationSearch.Text?.Trim() != query) return;
            var entries = new List<DrawerListEntry>();
            var grouped = hits.GroupBy(hit => hit.ConversationId).ToDictionary(group => group.Key, group => group.Take(2).ToArray());
            foreach (string id in grouped.Keys)
                if (_catalog.Find(id) is { } item) Add(item, grouped[id]);
            // Keep the desktop's ability to find a conversation by title even if the title
            // does not appear in a message.
            foreach (var item in _catalog.Chats)
                if (!grouped.ContainsKey(item.Id) && item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) Add(item, []);
            ConversationList.SetRows(entries);
            UpdateDrawerViewport();
            SearchEmpty.IsVisible = entries.Count == 0 && _conversationSearchExpanded;

            void Add(StoredConversation item, HistoryHit[] matches)
            {
                var row = DrawerHistoryRow(item, query, matches);
                // A detached Button has no applied template yet. Measure its labels directly
                // before reserving its slot in the virtualized drawer.
                var content = (StackPanel)row.Content!;
                content.Measure(new Size(Math.Max(180, ConversationList.Bounds.Width - 24), double.PositiveInfinity));
                entries.Add(new DrawerListEntry($"search:{revision}:{item.Id}", content.DesiredSize.Height + 20, () => row));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_windowClosed || stop.IsCancellationRequested) return;
            ConversationList.SetRows([]);
            Notice(error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_drawerHistoryStop, stop)) _drawerHistoryStop = null;
        }
    }

    private Button DrawerHistoryRow(StoredConversation item, string query, IReadOnlyList<HistoryHit> matches)
    {
        var labels = new StackPanel();
        var highlight = new SolidColorBrush(((ISolidColorBrush)this.FindResource("Primary")!).Color, .2);
        TextBlock Label(string value, bool title, string? prefix = null)
        {
            var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = title ? 16 : 12,
                LineHeight = title ? 22 : 16, MaxLines = title ? 1 : 2, FontWeight = title ? FontWeight.Medium : FontWeight.Normal,
                TextWrapping = title ? TextWrapping.NoWrap : TextWrapping.Wrap };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(title ? "OnSurface" : "Muted"));
            if (prefix is not null) text.Inlines!.Add(new Run(prefix + ": "));
            int cursor = 0;
            while (value.IndexOf(query, cursor, StringComparison.OrdinalIgnoreCase) is >= 0 and var at)
            {
                if (cursor < at) text.Inlines!.Add(new Run(value[cursor..at]));
                text.Inlines!.Add(new Run(value.Substring(at, query.Length)) { Background = highlight, FontWeight = FontWeight.Bold });
                cursor = at + query.Length;
            }
            if (cursor < value.Length) text.Inlines!.Add(new Run(value[cursor..]));
            return text;
        }
        labels.Children.Add(Label(item.Title, true));
        foreach (var hit in matches)
        {
            int at = Math.Max(0, hit.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase));
            int start = Math.Max(0, at - 20);
            int end = Math.Min(hit.Text.Length, at + query.Length + 20);
            if (start > 0 && char.IsLowSurrogate(hit.Text[start])) start--;
            if (end < hit.Text.Length && char.IsLowSurrogate(hit.Text[end])) end++;
            var snippet = (start > 0 ? "…" : "") + hit.Text[start..end] + (end < hit.Text.Length ? "…" : "");
            labels.Children.Add(Label(snippet, false, UiText.Get(hit.Role == StoredMessageRole.User ? "User" : "Model")));
        }
        var row = new MaterialButton { Name = "DrawerHistoryResult", Content = labels, Background = Brushes.Transparent, Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 2) };
        row.Click += (_, _) =>
        {
            if (ConversationSearch.Text?.Trim() != query || _catalog.Find(item.Id) is not { } current) return;
            SelectConversation(current);
            if (ClientSize.Width <= 960) CloseDrawer();
        };
        return row;
    }

    private bool _welcomeTyped, _welcomeShown;
    private FrameTimer? _welcomeMotion;

    private void InitializeWelcome() => Closed += (_, _) => _welcomeMotion?.Stop();

    private void UpdateWelcomeLanguage()
    {
        _welcomeMotion?.Stop();
        _welcomeMotion = null;
        string text = UiText.Get("Welcome to Agora.");
        AutomationProperties.SetName(Welcome, text);
        WelcomeText.Inlines!.Clear();
        WelcomeText.Text = text;
    }

    private void SetWelcomeVisible(bool visible)
    {
        Welcome.IsVisible = visible;
        if (_welcomeShown == visible) return;
        _welcomeShown = visible;
        UpdateWelcomeLanguage();
        if (!visible || _welcomeTyped) return;
        _welcomeTyped = true;
        if (ReducedMotion || WelcomeText.Foreground is not ISolidColorBrush ink) return;

        // Compose TEXT_GRADIENT reserves the full line, then fades in each code point.
        string text = WelcomeText.Text!;
        WelcomeText.Text = null;
        var brushes = new List<SolidColorBrush>();
        foreach (var rune in text.EnumerateRunes())
        {
            var brush = new SolidColorBrush(ink.Color, 0);
            brushes.Add(brush);
            WelcomeText.Inlines!.Add(new Run(rune.ToString()) { Foreground = brush });
        }
        long started = Stopwatch.GetTimestamp();
        _welcomeMotion = new FrameTimer(this, () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            for (int i = 0; i < brushes.Count; i++)
            {
                double age = elapsed - (i + 1) * 100;
                if (age < 0) break;
                brushes[i].Opacity = .16 + .84 * System.Math.Min(1, age / 420);
            }
            if (elapsed >= brushes.Count * 100 + 420) UpdateWelcomeLanguage();
        });
        _welcomeMotion.Start();
    }
}
