using System;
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
    private readonly DesktopRuntime _runtime;
    private long _draftEpoch;
    private IReadOnlyList<StoredConversation> _conversations = Array.Empty<StoredConversation>();
    private DurableGraphSnapshot? _graph;
    private string _conversationId = Guid.NewGuid().ToString("N");
    private bool _drawerOpen = true;
    private readonly HashSet<string> _submitting = new();
    private long _selectionEpoch;
    private OpenAiChatConfiguration? _configuration => _chatModels.Configuration;
    private bool _windowClosed;
    private readonly MaterialTextFieldMenu _textFieldMenu;

    private readonly IAsyncDisposable? _remoteServer;

    public MainWindow() : this(new DesktopRuntime(DesktopDataPaths.ForCurrentUser(), providerVault: ExecutionPlatform.Current.CreateVault())) {
        _notifications = new(_runtime, DesktopPlatform.Current.Notifications(_runtime.IsVoiceCall), ReadingChat);
        _remoteServer = FiloRemoteServer.Watch(_runtime);
    }

    internal MainWindow(DesktopRuntime runtime, IDesktopNotifications native) : this(runtime)
    {
        _notifications = new(runtime, native, ReadingChat);
    }

    public MainWindow(DesktopRuntime runtime)
    {
        _runtime = runtime;
        _draftEpoch = runtime.Store.CaptureDraftEpoch(_draftOwner);
        runtime.DraftWriter.Failed += DraftSaveFailed;
        runtime.InitializeDefaultSystemPrompt();
        UiText.Initialize(runtime);
        InitializeComponent();
        HorizontalEdgeFade.Attach(ComposerAttachmentScroll);
        ApplyLanguage();
        AddHandler(PointerPressedEvent, ClearTextFocusOutside, RoutingStrategies.Tunnel, handledEventsToo: true);
        DesktopPlatform.Current.AttachFrame(this);
        Closed += (_, _) =>
        {
            _windowClosed = true;
            _notifications?.Close();
            CloseRemoteSettings();
            DisposePeerSync();
            _runtime.DraftWriter.Failed -= DraftSaveFailed;
            StopVoiceSession();
            DetachQueue();
            _titleStop.Cancel(); _titleStop.Dispose();
            _modelSyncStop.Cancel();
            _modelSyncStop.Dispose();
            _runtime.Store.Changed -= OnStoreChanged;
            _runtime.StreamingCheckpoint -= OnStreamingCheckpoint;
            _runtime.Host.ReplyFinished -= OnReplyFinished;
            _runtime.AgentActivityChanged -= OnStoreChanged;
            _runtime.ShellConfirmation.Changed -= ShellInteractionChanged;
            _runtime.Questions.Changed -= ShellInteractionChanged;
            _runtime.AccountStateChanged -= OnAccountStateChanged;
            _providerEditor?.Detach();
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
        InitializeComposerAttachments();
        InitializeVoiceControls();
        InitializeContextPresentation();
        InitializeWelcome();
        _chatFrameTransition = new WebChatFrameTransition(ChatBody, Welcome, MessageScroll, () => ReducedMotion);
        Closed += (_, _) => _chatFrameTransition.Dispose();
        InitializeDetails();
        RestoreActiveProvider();
        DraftInput.TextChanging += (_, _) =>
        {
            if (!_loadingDraft && !_windowClosed && !_closingRuntime)
            {
                _runtime.DraftWriter.Queue(_draftOwner, DraftInput.Text ?? "", _draftEpoch);
                if (_draftOwner == "new-chat")
                    _composerDraft = _runtime.DraftWriter.WithPendingText(_draftOwner, _draftEpoch, _composerDraft);
            }
            UpdateCommands();
        };
        SizeChanged += (_, _) => UpdateDrawer();
        KeyDown += HandleKey;
        _runtime.Store.Changed += OnStoreChanged;
        _runtime.StreamingCheckpoint += OnStreamingCheckpoint;
        _runtime.Host.ReplyFinished += OnReplyFinished;
        Activated += (_, _) => ClearVisibleNotification();
        _runtime.AgentActivityChanged += OnStoreChanged;
        _runtime.ShellConfirmation.Changed += ShellInteractionChanged;
        _runtime.Questions.Changed += ShellInteractionChanged;
        InitializeAccountSubscription();
        Opened += async (_, _) =>
        {
            await ReloadAsync();
            await RestorePeerSyncAsync();
            _ = RestoreWebUiAsync();
            CrashReports.Note("Window.opened");
            await RunStartupDialogsAsync();
        };
        SelectConversation(null);
        UpdateDrawer();
    }

    private void ClearTextFocusOutside(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source) return;
        // During a dialog's entrance the compositor can still hit the old window panel.
        // Keep that stale press out of the page below and use the live field bounds for focus.
        if (ActiveOverlay is WebPageDialog dialog && OutsideInputLayer(source))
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

    private void ToggleDrawer(object? sender, RoutedEventArgs e)
    {
        if (_taskSource != null)
        {
            var task = _runtime.Automation.Tasks.FirstOrDefault(item => item.Id == _taskSource);
            SelectConversation(null);
            OpenSection(true);
            if (task != null) EditTask(task);
            return;
        }
        if (_agentParent != null && (_conversations.FirstOrDefault(c => c.Id == _agentParent) ??
            _runtime.Store.ReadChatHeader(_agentParent)) is { } parent)
        {
            SelectConversation(parent);
            return;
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
            if (!BackDetails()) HideDetails(); e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _threadSearch is not null && !Scrim.IsVisible) { DismissThreadSearch(); e.Handled = true; return; }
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
        ResizeDetails();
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
            if (conversation.Id == _conversationId && (_graph is not null || _loadingConversation || ConversationSwitching))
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
        CancelFreshMount();
        DismissThreadSearch();
        _branchVisual?.Presented.TrySetResult(false);
        _branchVisual = null;
        _messageScrollMotion?.Release();
        _loadingConversation = conversation is not null;
        _conversationId = conversation?.Id ?? Guid.NewGuid().ToString("N");
        ClearVisibleNotification();
        _graph = null;
        _graphCosts = null;
        _selectionEpoch++;
        StopVoiceSession();
        _moreMenu?.Close();
        _newChatModel = null;
        RefreshChatModel(conversation?.ModelId);
        ObserveQueue();
        UpdateChatTitle();
        RestoreComposerDraft(conversation?.Id ?? "new-chat");
        RenderGraph();
        RefreshToolsRow();
        RenderShellInteraction();
        MessageScroll.Offset = default;
        RenderConversations();
        if (ClientSize.Width <= 960) CloseDrawer();
        if (conversation is null) _loadingConversation = false;
    }

    private static WebSearchText Body(string text) => new()
    {
        Text = text, Classes = { "body" }
    };
}
