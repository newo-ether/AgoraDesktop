using System;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

public partial class MainWindow : Window
{
    private readonly SegmentDetails _segments;
    private readonly HtmlPreviewActions _htmlActions;
    private readonly PageMenus _menus;
    private readonly MessageDialogs _messageDialogs;
    private readonly PageDialogs _dialogs;
    private readonly ConversationTransfers _transfers;
    private readonly ManualCompaction _compact;
    private readonly CitationPresenter _citations;
    private readonly AttachmentEditor _attachmentEditor;
    private readonly LoopBackdrop _loopBackdrop;
    private readonly ConversationPrompts _prompts;
    private readonly ConversationCapsules _capsules;
    private readonly DesktopRuntime _runtime;
    private readonly ProviderSettingsSession _providerSession;
    private readonly ChatModelSelection _models;
    private readonly SessionToolPanels _toolPanels;
    private readonly ChatPresentation _presentation;
    private readonly ContextPresentation _context;
    private DurableGraphSnapshot? _graph => _path?.Graph;
    private string _conversationId = Guid.NewGuid().ToString("N");
    private bool _drawerOpen = true;
    private long _selectionEpoch;
    private OpenAiChatConfiguration? _configuration => _models.State.Configuration;
    private bool _windowClosed;
    private readonly MaterialTextFieldMenu _textFieldMenu;

    public MainWindow() : this(new DesktopRuntime(DesktopDataPaths.ForCurrentUser(), providerVault: ExecutionPlatform.Current.CreateVault())) {
        _notifications = new(_runtime, DesktopPlatform.Current.Notifications(_runtime.IsVoiceCall), ReadingChat);
        _runtime.RemoteServices.WatchFilo();
    }

    internal MainWindow(DesktopRuntime runtime, IDesktopNotifications native) : this(runtime)
    {
        _notifications = new(runtime, native, ReadingChat);
    }

    public MainWindow(DesktopRuntime runtime)
    {
        _runtime = runtime;
        _context = new(runtime.EstimateContextAsync, runtime.ReadContextOptions,
            runtime.RetainedContextMessageIdsAsync, ApplyContextUsage);
        runtime.InitializeDefaultSystemPrompt();
        UiText.Initialize(runtime);
        InitializeComponent();
        _providerSession = new(new ProviderModelSync(_runtime), _runtime, _runtime, this, DeleteGeometry);
        Task restored = Task.CompletedTask;
        _models = new(() => restored,
            id => _providerSession.Sync.ReadAsync(() => runtime.ReadChatModels(id, webSelector: true)),
            (owner, model) => _settingsWrites.RunAsync(() => runtime.SelectConversationModelAsync(owner, model)),
            () => ReloadAsync(), () => _selectionEpoch, () => _windowClosed || _closingRuntime,
            () => ConversationSwitching || ComposerLocked, ShowModel, UpdateCommands, RefreshContextUsage,
            RefreshMountedMessageCommands, Notice);
        _attachmentEditor = new(ComposerHost, System.IO.Path.Combine(runtime.Paths.Root, "media"),
            () => _windowClosed || _pageDialog != null || _attachmentViewer != null || ComposerLocked,
            () => _windowClosed || _closingRuntime, () => ReducedMotion, Notice, OpenPageDialogAsync,
            (items, index, media, dialog) => OpenAttachmentViewerAsync(items, index, media, dialog));
        _dialogs = new(Shell, UpdateOverlayInput, _attachmentEditor.TryOpen);
        _menus = new(Shell, _dialogs, () => ReducedMotion, UpdateOverlayInput);
        _messageDialogs = new(_dialogs, () => ReducedMotion, () => ClientSize.Height,
            model => runtime.ReadModelNames().Label(model));
        _htmlActions = new(Shell, _dialogs, ShareGeometry, () => ReducedMotion, Notice,
            (anchor, items) => OpenMessageMenu(anchor, items));
        _segments = new(DetailLayer, DetailBack, CloseDetails, DetailScroll, DetailTitle, DetailContent,
            () => ReducedMotion, AssistantBlocks, BindMarkdownMedia,
            () => new ToolDetailPanel(System.IO.Path.Combine(runtime.Paths.Root, "media"), () => ReducedMotion,
                (items, index, root) => OpenAttachmentViewerAsync(items, index, root, _pageDialog),
                role => ((ISolidColorBrush)this.FindResource(role)!).Color,
                uri => Launcher.LaunchUriAsync(uri), Notice) { Name = "ToolDetailPanel" });
        _citations = new(uri => Launcher.LaunchUriAsync(uri), DetailLayer, DetailContent);
        _transfers = new(_dialogs, () => ClientSize.Height, () => Clipboard, () => StorageProvider,
            () => ReducedMotion, Notice,
            (source, row) => runtime.Branches.ForkAsync(source, row), runtime.ShareConversation,
            async created => { await ReloadAsync(); SelectConversation(created); });
        _compact = new(this, Shell, runtime, () => _selectionEpoch, CurrentPage,
            () => _graph?.Messages.Count > 0, () => ReloadAsync(), runtime.CompactConfiguration,
            runtime.SaveCompactDialog, (id, options, replace) => runtime.CompactAsync(id, options.Configuration,
                options.Retain, options.Prompt, options.Preserve, expectedReplacement: replace));
        _loopBackdrop = new(LoopRise, LoopLabel, runtime.Automation, runtime.StopLoop,
            () => _conversationId, () => ReducedMotion, Notice);
        _prompts = new(InteractionHost, runtime.Questions, runtime.ShellConfirmation,
            () => _conversationId, () => _windowClosed || _closingRuntime, () => ReducedMotion,
            () => { _notifications?.RefreshPrompts(); UpdateDrawerViewport(); }, Notice);
        _capsules = new(InteractionHost, DrawerToggle, DetailLayer, DetailStats, DetailContent,
            () => _conversationId, () => _graph?.Conversation, () => _catalog, runtime.TaskSource,
            () => runtime.GroupSubagents, () => ReducedMotion, SelectConversation);
        ApplyLanguage();
        AddHandler(PointerPressedEvent, ClearTextFocusOutside, RoutingStrategies.Tunnel, handledEventsToo: true);
        DesktopPlatform.Current.AttachFrame(this);
        Closed += (_, _) =>
        {
            _windowClosed = true;
            CancelBranchDisplay();
            _notifications?.Close();
            CloseRemoteSettings();
            _ = Peers.CloseAsync();
            DetachRuntimeObservers();
            StopVoiceSession();
            _ = _voiceDevices.CloseAsync();
            CallBar.Dispose();
            VoiceInput.Dispose();
            _titleStop.Cancel(); _titleStop.Dispose();
        };
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        ConversationSearch.TextChanging += (_, _) =>
        {
            ClearConversationSearch.IsVisible = _conversationSearchExpanded && !string.IsNullOrEmpty(ConversationSearch.Text);
            RenderConversations();
        };
        InitializeOverlayInput();
        _textFieldMenu = new MaterialTextFieldMenu(this, (anchor, entries, at, closed) =>
            OpenMessageMenu(anchor, entries, onClosed: closed, at: at));
        InitializeShellPresentation();
        InitializeAppearance();
        InitializeComposer();
        ComposerHost.Initialize(this, runtime, () => ReducedMotion);
        ComposerHost.Changed += UpdateCommands;
        ComposerHost.Notice += Notice;
        ComposerHost.SelectionRequested += _attachmentEditor.TryOpen;
        ComposerHost.PreviewRequested += PreviewComposerAttachment;
        QueueHost.ItemsChanged += UpdateCommands;
        QueueHost.Notice += Notice;
        DraftInput.PastingFromClipboard += ComposerPasting;
        InitializeAttachmentDrop();
        InitializeVoiceControls();
        InitializeContextPresentation();
        InitializeWelcome();
        _chatFrameTransition = new ChatFrameTransition(ChatBody, Welcome, MessageScroll, () => ReducedMotion);
        Closed += (_, _) => _chatFrameTransition.Dispose();
        DetailLayer.Initialize(this, DraftInput, () => ReducedMotion);
        DetailLayer.Opening += UpdateOverlayInput;
        DetailLayer.Dismissed += UpdateDrawer;
        SizeChanged += (_, _) => UpdateDrawer();
        KeyDown += HandleKey;
        _presentation = new(runtime, () => Dispatcher.UIThread.Post(DrainStoreChanges),
            () => Dispatcher.UIThread.Post(DrainStreamingCheckpoints), OnReplyFinished);
        Activated += (_, _) => ClearVisibleNotification();
        _runtime.ShellConfirmation.Changed += _prompts.Changed;
        _runtime.Questions.Changed += _prompts.Changed;
        restored = _providerSession.RestoreAsync(runtime.RefreshProviderBindings, this);
        _toolPanels = new(DetailLayer, DetailScroll, DetailContent, DetailStats, DetailTitle,
            new(runtime.ReadChatThinking, runtime.SetChatSwitchAsync, runtime.SetChatLevelAsync,
                runtime.ChatTools, runtime.SetChatToolGroupAsync),
            () => _conversationId, () => _configuration, () => ReducedMotion, RefreshContextUsage, Notice);
        Opened += async (_, _) =>
        {
            await ReloadAsync();
            await Peers.RestoreAsync();
            if (_windowClosed || _closingRuntime) return;
            _ = RestoreWebUiAsync();
            CrashReports.Note("Window.opened");
            await new FeedbackDialogs(_runtime, this).RunStartupDialogsAsync(_runtime.Paths.Root);
        };
        SelectConversation(null);
        UpdateDrawer();
    }

    private void ClearTextFocusOutside(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source) return;
        // During a dialog's entrance the compositor can still hit the old window panel.
        // Keep that stale press out of the page below and use the live field bounds for focus.
        if (ActiveOverlay is MaterialPageDialog dialog && OutsideInputLayer(source))
        {
            e.Handled = true;
            if (dialog.Section.IsHitTestVisible && new Rect(dialog.Surface.Bounds.Size).Contains(e.GetPosition(dialog.Surface)))
            {
                foreach (var field in dialog.Section.GetVisualDescendants().OfType<TextBox>())
                {
                    if (!field.IsEffectivelyVisible || !field.IsEffectivelyEnabled || !field.IsHitTestVisible ||
                        !new Rect(field.Bounds.Size).Contains(e.GetPosition(field))) continue;
                    field.Focus(NavigationMethod.Pointer);
                    break;
                }
            }
            return;
        }
        if (FocusManager?.GetFocusedElement() is not TextBox input) return;
        if (source == input || input.IsVisualAncestorOf(source)) return;
        FocusManager.Focus(null);
    }

    private void OpenSettings(object? sender, RoutedEventArgs e) => ShowSettings();

    private async void ToggleDrawer(object? sender, RoutedEventArgs e)
    {
        if (_capsules.TaskSource != null)
        {
            var task = _runtime.Automation.Tasks.FirstOrDefault(item => item.Id == _capsules.TaskSource);
            SelectConversation(null);
            OpenSection(true);
            if (task != null) EditTask(task);
            return;
        }
        if (_capsules.AgentParent is { } parentId)
        {
            var id = _conversationId;
            var epoch = _selectionEpoch;
            try
            {
                var parent = _catalog.Find(parentId) ?? await _presentation.FindParentAsync(parentId);
                if (!CurrentPage(id, epoch) || parentId != _capsules.AgentParent) return;
                if (parent != null) { SelectConversation(parent); return; }
            }
            catch (Exception)
            {
                if (CurrentPage(id, epoch)) Notice(UiText.Get("Storage unavailable"));
                return;
            }
        }
        _drawerOpen = !_drawerOpen;
        if (ClientSize.Width > 960)
        {
            _drawerPinned = _drawerOpen;
            _runtime.Settings.Update(settings => settings["drawerPinned"] = _drawerPinned);
        }
        UpdateDrawer();
        if (_drawerOpen) DrawerSearchToggle.Focus();
    }

    private void DismissDrawer(object? sender, PointerPressedEventArgs e)
    {
        CloseDrawer();
        e.Handled = true;
    }

    private void HandleKey(object? sender, KeyEventArgs e)
    {
        if (_attachmentViewer is not null) { e.Handled = true; return; }
        // A dialog or menu owns input while open. Consume only Escape here: marking a printable
        // key handled would make Avalonia drop its WM_CHAR and swallow the typed character.
        if (_pageDialog is not null || _moreMenu is not null) { if (e.Key == Key.Escape) e.Handled = true; return; }
        if (_settingsShell is not null)
        {
            if (e.Key == Key.Escape)
            {
                if (_settingsPage is { } page) page.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else CloseSettings();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape && DetailLayer.IsVisible)
        {
            if (!_segments.BackDetails()) DetailLayer.HideDetails(); e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _search.IsOpen && !Scrim.IsVisible) { _search.Dismiss(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _conversationSearchExpanded && _drawerOpen)
        {
            SetConversationSearch(false); e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _drawerOpen)
        {
            CloseDrawer();
            e.Handled = true;
        }
    }

    private void CloseDrawer()
    {
        _drawerOpen = false;
        UpdateDrawer();
        DrawerToggle.Focus();
    }

    private void UpdateDrawer()
    {
        bool wide = ClientSize.Width > 960;
        if (_previousWide != wide)
        {
            _drawerOpen = wide && _drawerPinned;
            _previousWide = wide;
        }
        double drawerWidth = Math.Min(360, ClientSize.Width);
        Drawer.Width = drawerWidth;
        Drawer.IsVisible = true;
        Drawer.Margin = new Thickness(_drawerOpen ? 0 : -drawerWidth, 0, 0, 0);
        Scrim.IsVisible = _drawerOpen && !wide;
        Chat.Margin = new Thickness(_drawerOpen && wide ? drawerWidth : 0, 0, 0, 0);
        UpdateOverlayInput();
        DetailLayer.ResizeDetails();
        ResizeConversationSearch();
        UpdateScrollBottom();
    }

    private void NewChat(object? sender, RoutedEventArgs e) => SelectConversation(null);

    internal void StartNewChat() => SelectConversation(null);

    private void SelectConversation(StoredConversation? conversation)
    {
        if (conversation is not null)
        {
            if (conversation.Id == _pendingConversationId) return;
            if (conversation.Id == _conversationId && (_graph is not null && ComposerHost.Session.Current || _loadingConversation || ConversationSwitching))
            {
                // Re-selecting the visible chat before another selection mounts keeps its draft and scroll.
                if (_pendingConversationId is not null) _conversationCover?.Cancel();
                return;
            }
            _ = OpenConversationAsync(conversation);
            return;
        }
        _conversationCover?.Cancel();
        ApplyConversationSelection(null);
    }

    private void ApplyConversationSelection(StoredConversation? conversation)
    {
        _search.Dismiss();
        _switchDestination = null;
        CancelBranchDisplay();
        _messageScrollMotion?.Release();
        BeginSelection(conversation is not null);
        _conversationId = conversation?.Id ?? Guid.NewGuid().ToString("N");
        ClearVisibleNotification();
        _path = null;
        _graphCosts = null;
        _selectionEpoch++;
        _context.Select(_conversationId);
        _presentation.Select(_conversationId);
        _presentation.Resume();
        StopVoiceSession();
        _moreMenu?.Close();
        _models.Draft = null;
        RefreshChatModel(conversation?.ModelId);
        QueueHost.Disconnect();
        if (conversation != null) QueueHost.Observe(_runtime, _conversationId);
        UpdateChatTitle();
        ComposerHost.Mount(conversation?.Id ?? "new-chat");
        RenderGraph();
        _capsules.Refresh();
        _prompts.Render();
        MessageScroll.Offset = default;
        RenderConversations();
        if (ClientSize.Width <= 960) CloseDrawer();
    }

    private static SearchableTextBlock Body(string text) => new()
    {
        Text = text, Classes = { "body" }
    };
}
