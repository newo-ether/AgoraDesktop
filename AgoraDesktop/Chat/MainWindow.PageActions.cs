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
    private bool _pageActionBusy;
    private const string ForkGeometry = "M14 4l2.29 2.29-2.88 2.88 1.42 1.42 2.88-2.88L20 10V4zm-4 0H4v6l2.29-2.29 4.71 4.7V20h2v-8.41l-5.29-5.3z";
    private const string ShareGeometry = "M18 16.08 C17.24 16.08 16.56 16.38 16.04 16.85 L8.91 12.7 C8.96 12.47 9 12.24 9 12 C9 11.76 8.96 11.53 8.91 11.3 L15.96 7.19 C16.5 7.69 17.21 8 18 8 C19.66 8 21 6.66 21 5 C21 3.34 19.66 2 18 2 C16.34 2 15 3.34 15 5 C15 5.24 15.04 5.47 15.09 5.7 L8.04 9.81 C7.5 9.31 6.79 9 6 9 C4.34 9 3 10.34 3 12 C3 13.66 4.34 15 6 15 C6.79 15 7.5 14.69 8.04 14.19 L15.16 18.35 C15.11 18.56 15.08 18.78 15.08 19 C15.08 20.61 16.39 21.92 18 21.92 C19.61 21.92 20.92 20.61 20.92 19 C20.92 17.39 19.61 16.08 18 16.08 z";
    private const string PromptGeometry = RoundedIcons.Psychology;

    private void OpenPageActions()
    {
        bool ready = _graph is not null && !ConversationSwitching && !_pageActionBusy && !IsSubmitting(_conversationId);
        bool enabled = ready && !_graph!.Runs.Any(run => run.IsLive);
        var current = _graph?.Conversation;
        OpenMessageMenu(MoreButton,
        [
            new("ThreadSearchMenu", UiText.Get("Search"), "M15.5 14h-.79l-.28-.27A6.5 6.5 0 1 0 13.73 14.43l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z", OpenThreadSearch, ready),
            new("SystemPromptMenu", UiText.Get("System Prompt"), PromptGeometry, async () => await PickSystemPromptAsync(), !ConversationSwitching && !_pageActionBusy),
            .. SyncMenuEntries(current, !ConversationSwitching && !_pageActionBusy && !ComposerLocked),
            new("ForkConversationMenu", UiText.Get("Fork Conversation"), ForkGeometry, async () => await ForkConversationDialogAsync(), enabled),
            new("ShareConversationMenu", UiText.Get("Share"), ShareGeometry, async () => await ShareConversationDialogAsync(), enabled),
            new("RenameChatMenu", UiText.Get("Rename"), EditGeometry, async () => await RenameConversationAsync(current!), ready),
            new("DeleteChatMenu", ChatDeleteLabel(current?.Id), DeleteGeometry, async () => await DeleteConversationAsync(current!), enabled, true)
        ]);
    }

    private async Task ForkConversationDialogAsync(string? messageId = null)
    {
        string source = _conversationId;
        var dialog = new MaterialPageDialog(messageId is null ? UiText.Get("Fork Conversation?") : UiText.Get("Fork From Here?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Create a copy of this conversation. The current conversation stays unchanged."), FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        dialog.Section.Children.Add(body);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelFork");
        var fork = MaterialControls.DialogAction("Fork", "ConfirmFork");
        Agora.Storage.StoredConversation? created = null;
        cancel.Click += (_, _) => dialog.Dismiss();
        fork.Click += async (_, _) =>
        {
            if (_pageActionBusy) return;
            _pageActionBusy = true; dialog.CanDismiss = false; cancel.IsEnabled = fork.IsEnabled = false;
            fork.Content = new MaterialCircularProgress(20, 3, ReducedMotion);
            ((MaterialCircularProgress)fork.Content).Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
            try
            {
                created = await _runtime.Branches.ForkAsync(source, messageId);
                dialog.CanDismiss = true; dialog.Dismiss("forked");
            }
            catch (Exception error)
            {
                Notice(error.Message); dialog.CanDismiss = true; cancel.IsEnabled = fork.IsEnabled = true;
                fork.Content = new TextBlock { Text = UiText.Get("Fork"), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium, LetterSpacing = .1 };
            }
            finally { _pageActionBusy = false; }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(fork); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
        if (created is not null) { await ReloadAsync(); SelectConversation(created); }
    }

    private async Task ShareConversationDialogAsync(string? messageId = null)
    {
        string source = _conversationId;
        var dialog = new MaterialPageDialog(UiText.Get("Share"), ReducedMotion);
        var output = new MaterialPlainTextField { Name = "ShareOutput", IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20, Padding = new Thickness(2),
            VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 240, MaxHeight = ClientSize.Height * .5, Margin = new Thickness(0, 12, 0, 0), Background = Brushes.Transparent };
        var loading = new MaterialCircularProgress(24, 3, ReducedMotion) { HorizontalAlignment = HorizontalAlignment.Left };
        loading.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        // The browser textarea is inline-level and retains its 7px baseline descent below the box.
        var content = new Grid { Margin = new Thickness(0, 0, 0, 7) }; content.Children.Add(loading);
        dialog.Section.Children.Add(content);
        var close = MaterialControls.DialogAction("Close", "CloseShare");
        var copy = MaterialControls.DialogAction("Copy", "CopyShare");
        var download = MaterialControls.DialogAction("Download", "DownloadShare");
        copy.IsVisible = download.IsVisible = false;
        close.Click += (_, _) => dialog.Dismiss();
        copy.Click += async (_, _) =>
        {
            try { if (Clipboard is null) throw new InvalidOperationException(); await Clipboard.SetTextAsync(output.Text ?? ""); Notice(UiText.Get("Copied")); }
            catch (Exception) { Notice(UiText.Get("Copy failed")); }
        };
        download.Click += async (_, _) =>
        {
            try
            {
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = UiText.Get("Share"), SuggestedFileName = "conversation.md", DefaultExtension = "md",
                    FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown"] }] });
                if (file is null) return;
                await using var stream = await file.OpenWriteAsync(); stream.SetLength(0);
                await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)); await writer.WriteAsync(output.Text);
            }
            catch (Exception error) { Notice(UiText.Detail(UiText.Get("Download Failed"), error.GetType().Name)); }
        };
        dialog.Footer.Children.Add(close); dialog.Footer.Children.Add(copy); dialog.Footer.Children.Add(download); dialog.Section.Children.Add(dialog.Footer);
        var completion = OpenPageDialogAsync(dialog, close);
        try
        {
            string text = await Task.Run(() => _runtime.ShareConversation(source, messageId));
            if (ReferenceEquals(_pageDialog, dialog))
            { output.Text = text; content.Children.Clear(); content.Children.Add(output); copy.IsVisible = download.IsVisible = true; }
        }
        catch (Exception error) { Notice(error.Message); dialog.Dismiss(); }
        await completion;
    }

    private sealed record CompactOptions(OpenAiChatConfiguration Configuration, int Retain, string Prompt, bool Preserve);

    private async Task ConfigureCompactAsync()
    {
        if (_configuration is not { } configuration || _pageDialog != null || _windowClosed || _closingRuntime) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        CompactOptions? options = null;
        var dialog = new CompactDialog(this, Shell, _runtime, configuration.Model, choice =>
        {
            if (!CurrentPage(id, epoch)) return;
            var selected = _runtime.CompactConfiguration(configuration, choice.Model, choice.PreserveSystemPrompt);
            _runtime.SaveCompactDialog(choice.Prompt, choice.RetainCount, choice.PreserveSystemPrompt,
                choice.Model == configuration.Model ? null : choice.Model);
            options = new CompactOptions(selected, choice.RetainCount, choice.Prompt, choice.PreserveSystemPrompt);
        });
        if (await OpenPageDialogAsync(dialog) == "compact" && options != null && CurrentPage(id, epoch))
            await RunCompactAsync(id, options);
    }

    private async Task RunCompactAsync(string id, CompactOptions options, StoredMessage? replace = null)
    {
        var epoch = _selectionEpoch;
        bool Current() => CurrentPage(id, epoch);
        if (!Current()) return;
        try
        {
            var run = await Task.Run(() => _runtime.CompactAsync(id, options.Configuration, options.Retain, options.Prompt,
                options.Preserve, expectedReplacement: replace));
            if (run is null)
            {
                if (!Current()) return;
                var hasHistory = _graph?.Messages.Count > 0;
                Notice(UiText.Get(hasHistory ? "Wait for the current generation to finish" : "Open a conversation first"));
                return;
            }
            if (Current()) await ReloadAsync();
            var result = await run.Completion;
            if (!Current()) return;
            if (!result.Persisted) Notice(UiText.Get("Compact could not be saved. Recovery is required."));
            await ReloadAsync();
        }
        catch (CompactCapacityException error) { if (Current()) Notice(error.Message); }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Compact failed"), error.GetType().Name)); }
    }

    private async Task RecompactAsync(StoredMessage row)
    {
        if (_configuration is not { } configuration) return;
        var options = _runtime.ReadContextOptions();
        var model = options.Model ?? configuration.Model;
        bool preserve = options.PreserveSystemPrompt;
        OpenAiChatConfiguration selected;
        try { selected = _runtime.CompactConfiguration(configuration, model, preserve); }
        catch (InvalidOperationException error) { Notice(UiText.Get(error.Message)); return; }
        await RunCompactAsync(row.ConversationId, new CompactOptions(selected, options.RetainCount,
            options.Prompt, preserve), row);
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
            if (!dialog.CanDismiss || !dialog.Section.IsHitTestVisible || _pageDialog != dialog ||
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
                    await _runtime.DeleteCompactAsync(row.ConversationId, row.Id, expected: row);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    if (CurrentPage(row.ConversationId, epoch)) await ReloadAsync();
                }, CoverLayoutSample);
            }
            catch
            {
                if (_pageDialog != dialog) return;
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
        await OpenPageDialogAsync(dialog, cancel);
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
                    async () => { if (Current()) await RecompactAsync(displayed); }, idle && _configuration is not null),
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

    private Control? AnswerActions(StoredMessage row)
    {
        var actions = MessageActions(row);
        if (actions is null) return null;
        var sources = CitationSegments.Read(row.Payload.Element);
        if (sources.Count == 0) return actions;
        var icon = SettingsControls.Glyph(RoundedIcons.Link, 18);
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("CardInk"));
        string title = $"{sources.Count} {ToolStrings.Get(UiText.Language, "citation_sources")}";
        var summary = SourceButton(title, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { icon, new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.SemiBold } }
        });
        summary.Name = "AnswerSources";
        summary.MinHeight = 36; summary.Margin = new Thickness(-4, 8, 0, 0);
        summary.Padding = new Thickness(16, 8);
        summary.Click += (_, _) => ShowSources(sources.ToArray());
        return new StackPanel { Children = { summary, actions } };
    }

    internal static Button SourceButton(string label, Control content)
    {
        var button = new MaterialButton
        {
            Content = content, CornerRadius = new CornerRadius(32), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = 0, MinHeight = 0
        };
        button.Bind(BackgroundProperty, button.GetResourceObservable("Tonal2"));
        button.Bind(ForegroundProperty, button.GetResourceObservable("CardInk"));
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal static void FadeSource(Control control)
    {
        control.Opacity = 0;
        control.AttachedToVisualTree += Begin;
        void Begin(object? sender, VisualTreeAttachmentEventArgs args)
        {
            control.AttachedToVisualTree -= Begin;
            if (TopLevel.GetTopLevel(control) is MainWindow { ReducedMotion: true }) { control.Opacity = 1; return; }
            var clock = Stopwatch.StartNew();
            FrameTimer? timer = null;
            timer = new FrameTimer(control, () =>
            {
                control.Opacity = Math.Min(1, clock.Elapsed.TotalMilliseconds / 320);
                if (control.Opacity >= 1) timer!.Stop();
            });
            control.DetachedFromVisualTree += (_, _) => { timer.Stop(); control.Opacity = 1; };
            timer.Start();
        }
    }

    private void OpenSources(CitationRecord[] sources)
    {
        if (sources.Length == 1) OpenCitation(sources[0]);
        else ShowSources(sources);
    }

    // Android AssistantMessageContent onSingleCitationActivate: open the safe URL, and keep the
    // source in front of the reader when the link cannot be opened.
    private async void OpenCitation(CitationRecord source)
    {
        if (CitationPolicy.SafeHttpUrl(source.Url) is not { } safe) { ShowSources([source]); return; }
        try
        {
            if (!await Launcher.LaunchUriAsync(new Uri(safe))) ShowSources([source]);
        }
        catch (Exception) { ShowSources([source]); }
    }

    private void ShowSources(CitationRecord[] sources)
    {
        string sourcesLabel = ToolStrings.Get(UiText.Language, "citation_sources");
        var visit = DetailLayer.Open($"{sources.Length} {sourcesLabel}");
        int index = 0;
        foreach (var source in sources)
        {
            var number = new TextBlock
            {
                Text = (++index).ToString(), FontSize = 13, FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = .8
            };
            number.Bind(TextBlock.ForegroundProperty, number.GetResourceObservable("Muted"));
            var tint = new Border { CornerRadius = new CornerRadius(14), Opacity = .12 };
            tint.Bind(Border.BackgroundProperty, tint.GetResourceObservable("Muted"));
            var badge = new Grid { Width = 28, Height = 28, Children = { tint, number } };
            var title = new TextBlock { Text = source.Title, FontSize = 15, LineHeight = 20, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
            title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
            var labels = new StackPanel { Children = { title } };
            string metadata = string.Join(" - ", new[] { source.FileName, source.Location }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
            if (metadata.Length > 0)
            {
                var detail = new TextBlock { Text = metadata, FontSize = 13, LineHeight = 18, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
                detail.Bind(TextBlock.ForegroundProperty, detail.GetResourceObservable("Muted"));
                labels.Children.Add(detail);
            }
            Grid.SetColumn(labels, 1);
            var button = new MaterialButton
            {
                Name = "CitationSource", Padding = new Thickness(14, 10),
                CornerRadius = new CornerRadius(32), ClipToBounds = true, Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*"), ColumnSpacing = 12, Children = { badge, labels } }
            };
            AutomationProperties.SetName(button,
                ToolStrings.Get(UiText.Language, "citation_source_accessibility", index, source.Title));
            button.Click += (_, _) => visit.Dismiss(() => OpenCitation(source));
            FadeSource(badge);
            FadeSource(button);
            DetailContent.Children.Add(button);
        }
    }
}
