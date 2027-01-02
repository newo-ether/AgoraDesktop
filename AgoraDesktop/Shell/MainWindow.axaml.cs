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
    private readonly SystemPromptPicker _promptPicker;
    private readonly ConversationTransfers _transfers;
    private readonly ManualCompaction _compact;
    private readonly CitationPresenter _citations;
    private readonly ConversationMedia _media;
    private readonly ComposerFileInput _fileInput;
    private readonly DrawerEdgeFade _drawerEdge;
    private readonly ScrollAffordances _scrollFeedback;
    private readonly AttachmentEditor _attachmentEditor;
    private readonly LoopBackdrop _loopBackdrop;
    private readonly ConversationPrompts _prompts;
    private readonly ConversationCapsules _capsules;
    private readonly ConversationDrawer _drawer;
    private readonly DrawerDialogs _chatDialogs;
    private readonly TaskNavigation _taskNavigation;
    private readonly PeerNavigation _peerNavigation;
    private PeerConversationActions PeerChats => _peerNavigation.Chats;
    internal Task PendingPeerSettingsActions => _peerNavigation.Session.Actions.Pending;
    private readonly WelcomePresentation _welcome;
    private readonly WindowAppearance _appearance;
    private readonly WindowLanguage _language;
    internal DesktopAppearanceOptions MarkdownOptions => _appearance.Options;
    private readonly VoiceControls _voice;
    private readonly VoiceReadActions _reading;
    internal VoiceCallBar CallBar => _voice.CallBar;
    internal VoiceInputBar VoiceInput => _voice.Input;
    private readonly IAsyncDisposable _profile;
    private readonly SettingsPanels _panels;
    private readonly DataSettings _dataSettings;
    private readonly DesktopRemoteServices _remoteServices;
    private readonly BranchCommands _branches;
    private readonly IConversationContextActions _contextActions;
    private readonly WindowPreferences _preferences;
    private readonly string _dataRoot;
    private readonly ProviderSettingsSession _providerSession;
    private readonly ChatModelSelection _models;
    private readonly ChatPresentation _presentation;
    private readonly ContextPresentation _context;
    private DurableGraphSnapshot? _graph => _path?.Graph;
    private string _conversationId = Guid.NewGuid().ToString("N");
    private bool _drawerOpen = true;
    private long _selectionEpoch;
    private OpenAiChatConfiguration? _configuration => _models.State.Configuration;
    private bool _windowClosed;
    private readonly MaterialTextFieldMenu _textFieldMenu;

    public MainWindow() : this(new DesktopRuntime(DesktopDataPaths.ForCurrentUser(),
        providerVault: ExecutionPlatform.Current.CreateVault()), interactive: true) { }

    internal MainWindow(DesktopRuntime runtime, IDesktopNotifications native) : this(runtime)
    {
        _notifications = new(runtime, native, ReadingChat);
    }

    public MainWindow(DesktopRuntime runtime) : this(runtime, interactive: false) { }

    internal MainWindow(DesktopRuntime runtime, bool interactive, IAudioDevices? audioDevices = null)
    {
        _profile = runtime;
        _remoteServices = runtime.RemoteServices;
        _contextActions = runtime;
        _branches = runtime.Branches;
        _dataRoot = runtime.Paths.Root;
        _preferences = new(runtime.Settings);
        _context = new(runtime.EstimateContextAsync, runtime.ReadContextOptions,
            runtime.RetainedContextMessageIdsAsync, ApplyContextUsage);
        runtime.InitializeDefaultSystemPrompt();
        UiText.Initialize(runtime.Settings.Language);
        InitializeComponent();
        _providerSession = new(new ProviderModelSync(runtime), runtime, runtime, this, DeleteGeometry);
        Task restored = Task.CompletedTask;
        _models = new(() => restored,
            id => _providerSession.Sync.ReadAsync(() => runtime.ReadChatModels(id, webSelector: true)),
            (owner, model) => _settingsWrites.RunAsync(() => runtime.SelectConversationModelAsync(owner, model)),
            () => ReloadAsync(), () => _selectionEpoch, () => _windowClosed || _closingRuntime,
            () => ConversationSwitching || ComposerLocked, label =>
            {
                if (label != null) ModelSlot.ShowLabel(label, ReducedMotion);
                ToolsButton.IsEnabled = label != null;
            }, UpdateCommands, RefreshContextUsage,
            RefreshMountedMessageCommands, Notice);
        _dialogs = new(Shell, UpdateOverlayInput, () => _attachmentEditor?.TryOpen());
        _media = new(Shell, _dataRoot, runtime.MarkdownMedia, _dialogs, () => ReducedMotion,
            () => _selectionEpoch, CurrentPage, () => _path, AssistantBlocks, UpdateOverlayInput, UpdateDrawer, Notice);
        _attachmentEditor = new(ComposerHost, System.IO.Path.Combine(_dataRoot, "media"),
            () => _windowClosed || _dialogs.Current != null || _media.Viewer != null || ComposerLocked,
            () => _windowClosed || _closingRuntime, () => ReducedMotion, Notice, _dialogs.OpenAsync,
            (items, index, media, dialog) => _media.OpenAttachmentViewerAsync(items, index, media, dialog));
        _fileInput = new(ComposerHost, _media, _attachmentEditor, _dataRoot, () => ComposerLocked,
            () => _windowClosed, () => _closingRuntime, () => ActiveOverlay == null && !ConversationSwitching &&
                !ComposerLocked && AttachButton.IsEffectivelyEnabled && AttachButton.IsEffectivelyVisible, Notice);
        _menus = new(Shell, _dialogs, () => ReducedMotion, UpdateOverlayInput);
        _messageDialogs = new(_dialogs, () => ReducedMotion, () => ClientSize.Height,
            model => runtime.ReadModelNames().Label(model));
        _htmlActions = new(Shell, _dialogs, ShareGeometry, () => ReducedMotion, Notice,
            (anchor, items) => OpenMessageMenu(anchor, items));
        _segments = new(DetailLayer, DetailBack, CloseDetails, DetailScroll, DetailTitle, DetailContent,
            () => ReducedMotion, AssistantBlocks, _media.BindMarkdownMedia,
            () => new ToolDetailPanel(System.IO.Path.Combine(_dataRoot, "media"), () => ReducedMotion,
                (items, index, root) => _media.OpenAttachmentViewerAsync(items, index, root, _dialogs.Current),
                role => ((ISolidColorBrush)this.FindResource(role)!).Color,
                uri => Launcher.LaunchUriAsync(uri), Notice) { Name = "ToolDetailPanel" });
        _citations = new(uri => Launcher.LaunchUriAsync(uri), DetailLayer, DetailContent);
        _transfers = new(_dialogs, () => ClientSize.Height, () => Clipboard, () => StorageProvider,
            () => ReducedMotion, Notice,
            (source, row) => _branches.ForkAsync(source, row), runtime.ShareConversation,
            async created => { await ReloadAsync(); SelectConversation(created); });
        _compact = new(this, Shell, runtime, () => _selectionEpoch, CurrentPage,
            () => _graph?.Messages.Count > 0, () => ReloadAsync(), runtime.CompactConfiguration,
            runtime.SaveCompactDialog, (id, options, replace) => runtime.CompactAsync(id, options.Configuration,
                options.Retain, options.Prompt, options.Preserve, expectedReplacement: replace));
        _loopBackdrop = new(LoopRise, LoopLabel, runtime.Automation, runtime, runtime.StopLoop,
            () => _conversationId, () => ReducedMotion, Notice);
        _prompts = new(InteractionHost, runtime.Questions, runtime.ShellConfirmation,
            () => _conversationId, () => _windowClosed || _closingRuntime, () => ReducedMotion,
            () => { _notifications?.RefreshPrompts(); _drawer?.UpdateViewport(); }, Notice);
        _capsules = new(InteractionHost, DrawerToggle, DetailLayer, DetailStats, DetailContent,
            () => _conversationId, () => _graph?.Conversation, () => _catalog, runtime.TaskSource,
            () => runtime.GroupSubagents, () => ReducedMotion, SelectConversation);
        _welcome = new(this, Welcome, WelcomeText, () => ReducedMotion);
        _drawerEdge = new(this, DrawerScroll);
        _scrollFeedback = new(this, MessageScroll, BottomSurface, ScrollBottomSlot, ScrollBottomButton,
            () => ReducedMotion, () => (ComposerHost.Bounds.Height, InteractionHost.Lift, _composerExpanded), ReadScrollContext);
        _peerNavigation = CreatePeerNavigation(service => runtime.BrowserSync = service,
            () => runtime.ReadChatCatalog(creationOrder: true), runtime.TaskSource);
        (_drawer, _chatDialogs) = CreateDrawer(runtime, runtime);
        _promptPicker = new(runtime, runtime.Settings.ReadActivePromptId, _dialogs, _menus,
            () => _windowClosed, () => ReducedMotion, () => ClientSize.Height, Notice);
        _taskNavigation = new(runtime, this, () => _settingsDestination == "tasks" ? _settingsPage : null,
            _promptPicker.SelectAsync, CloseSettings, OpenConversationAsync, _chatDialogs.DeleteConversationAsync);
        _language = CreateLanguage(runtime.Settings.Language);
        var voiceDevices = (audioDevices ?? DesktopPlatform.Current.Audio.Devices) is { } catalog
            ? new VoiceDevices(catalog, runtime.Settings.Voice) : null;
        _panels = CreateSettingsPanels(runtime, voiceDevices);
        _language.Apply();
        AddHandler(PointerPressedEvent, ClearTextFocusOutside, RoutingStrategies.Tunnel, handledEventsToo: true);
        DesktopPlatform.Current.AttachFrame(this);
        Closed += (_, _) =>
        {
            _windowClosed = true;
            CancelBranchDisplay();
            _notifications?.Close();
            _panels.CloseRemote();
            _ = _peerNavigation.Session.CloseAsync();
            DetachRuntimeObservers();
            _ = _voice?.CloseAsync(action => action());
            _chatDialogs.Titles.Dispose();
            _drawer.Dispose();
        };
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        ConversationSearch.TextChanging += (_, _) =>
        {
            ClearConversationSearch.IsVisible = _conversationSearchExpanded && !string.IsNullOrEmpty(ConversationSearch.Text);
            _drawer.Render();
        };
        InitializeOverlayInput();
        _textFieldMenu = new MaterialTextFieldMenu(this, (anchor, entries, at, closed) =>
            OpenMessageMenu(anchor, entries, onClosed: closed, at: at));
        InitializeShellPresentation();
        _appearance = new(this, runtime.ReadAppearanceOptions, runtime.PublishWebUiTheme,
            sticky => _messageScrollMotion?.SetStickToBottom(sticky), ConfigureShellMotion, RefreshAppearanceRows);
        _appearance.Initialize();
        InitializeComposer();
        runtime.ConfigureImagePreparer(runtime.PrepareDraftImageAsync);
        ComposerHost.Initialize(this, runtime, System.IO.Path.Combine(_dataRoot, "media"), () => ReducedMotion);
        ComposerHost.Changed += UpdateCommands;
        ComposerHost.Notice += Notice;
        ComposerHost.SelectionRequested += _attachmentEditor.TryOpen;
        ComposerHost.PreviewRequested += _fileInput.PreviewComposerAttachment;
        QueueHost.ItemsChanged += UpdateCommands;
        QueueHost.Notice += Notice;
        DraftInput.PastingFromClipboard += _fileInput.ComposerPasting;
        _fileInput.InitializeAttachmentDrop(Chat);
        (_voice, _reading) = CreateVoiceControls(runtime, runtime, runtime.SetVoiceCall, voiceDevices ?? new VoiceDevices(null, runtime.Settings.Voice));
        _voice.Refresh();
        InitializeContextPresentation();
        Closed += (_, _) => _welcome.Dispose();
        _chatFrameTransition = new ChatFrameTransition(ChatBody, Welcome, MessageScroll, () => ReducedMotion);
        Closed += (_, _) => _chatFrameTransition.Dispose();
        DetailLayer.Initialize(this, DraftInput, () => ReducedMotion);
        DetailLayer.Opening += UpdateOverlayInput;
        DetailLayer.Dismissed += UpdateDrawer;
        SizeChanged += (_, _) => UpdateDrawer();
        KeyDown += HandleKey;
        _presentation = new(runtime, () => Dispatcher.UIThread.Post(DrainStoreChanges),
            () => Dispatcher.UIThread.Post(DrainStreamingCheckpoints), OnReplyFinished);
        QueueHost.Initialize(_presentation.WatchQueue);
        _dataSettings = new(runtime, runtime.BackupSettings, this, _dataRoot, () => StorageProvider,
            _presentation.ReadFootprints, () => (FocusManager?.GetFocusedElement() as Control)?.Name);
        Activated += (_, _) => ClearVisibleNotification();
        _prompts.Attach();
        restored = _providerSession.RestoreAsync(runtime.RefreshProviderBindings, this);
        InitializeComposerMenus(runtime, runtime.EditGenerationParameters, runtime.ReadModelNames);
        Opened += async (_, _) =>
        {
            await ReloadAsync();
            await _peerNavigation.Session.RestoreAsync();
            if (_windowClosed || _closingRuntime) return;
            _ = RestoreWebUiAsync();
            CrashReports.Note("Window.opened");
            await new FeedbackDialogs(runtime, this).RunStartupDialogsAsync(_dataRoot);
        };
        SelectConversation(null);
        UpdateDrawer();
        if (interactive)
        {
            _notifications = new(runtime, DesktopPlatform.Current.Notifications(runtime.IsVoiceCall), ReadingChat);
            _remoteServices.WatchFilo();
        }
    }

    private SettingsPanels CreateSettingsPanels(DesktopRuntime runtime, VoiceDevices? devices)
    {
        var settings = runtime.Settings;
        var panels = new SettingsPanels(this, settings.Documentation, _dataRoot);
        panels.BindGeneral(runtime, () => _appearance.Apply(), settings.Language, _language.Rebuild,
            runtime, settings.AutoUpdate, settings.ConversationSearch);
        panels.BindAgent(runtime, settings.Agents, _capsules.Refresh, settings.Automation, settings.AskUser,
            settings.QuestionTimeout, () => runtime.QuestionTimeoutMinutes);
        panels.BindModels(runtime, settings.Images, runtime, settings.ReplayReasoning, runtime, runtime, settings.Titles);
        panels.BindVoice(this, runtime, runtime, settings.Voice, devices);
        panels.BindPrompts(this, runtime, settings.ReadActivePromptId, settings.Instructions, runtime.Skills,
            runtime.Memories, runtime.ActiveMemory);
        panels.BindEditors(runtime.ShellDevices, runtime.McpServers, runtime.Mcp,
            () => RemoteServiceManager ?? new Agora.Execution.FiloManagement.FiloManager(runtime));
        panels.BindServices(() => runtime.SearchConfiguration, runtime.NetworkProxy, () => _remoteServices.WebUi,
            runtime.Usage, runtime.ReadModelNames);
        return panels;
    }

    private void InitializeComposerMenus(IChatSessionTools commands,
        Func<string, DesktopModelReference?, GenerationParameterEdit> edit, Func<DesktopModelNames> names)
    {
        ComposerMenuState Current() => new(_conversationId, _selectionEpoch, _graph?.Conversation,
            _models.State.Selected?.Reference, _configuration, ConversationSwitching || ComposerLocked || _loadingConversation,
            _graph?.Runs.Any(run => run.IsLive) == true, _windowClosed || _closingRuntime);
        var panels = new SessionToolPanels(DetailLayer, DetailScroll, DetailContent, DetailStats, DetailTitle,
            commands, () => _conversationId, () => _configuration, () => ReducedMotion, RefreshContextUsage, Notice);
        var tools = new ComposerToolMenu(Current, panels, commands, this, _menus, _compact,
            edit, RefreshContextUsage);
        var models = new ComposerModelMenu(Current, _models, _menus, () => ActiveOverlay, names);
        ToolsButton.Click += (_, _) => tools.Show(ToolsButton);
        ModelButton.Click += async (_, _) => await models.ShowAsync(ModelButton);
    }

    private WindowLanguage CreateLanguage(SettingValue<string?> language) => new(this, _welcome, _context,
        () => UiText.Initialize(language),
        () => _settingsShell == null || _closingRuntime || _windowClosed ? null : _settingsPage,
        () =>
        {
            _drawer.Render();
            UpdateChatTitle();
            _loopBackdrop.UpdateLoopCountdown();
            _ = _models.LoadChatModelAsync(_models.Presented);
            _settingsNavigation?.Close();
            UnmountSettings(_settingsShell!);
            OpenSection(false, "language", preserveFocus: true);
        });

    private void RefreshAppearanceRows()
    {
        if (_graph is null) return;
        foreach (var cached in _mounted.Rows.Values.ToArray())
        {
            var flags = _mounted.FlagsFor(cached.Row.Id);
            cached.Control.Child = null;
            cached.Control.Child = MessageRow(cached.Row, flags.Continuation, flags.TurnTail);
        }
        _search.Paint();
        ApplyContextRollout();
    }

    private PeerNavigation CreatePeerNavigation(Action<Agora.Execution.Sync.PeerSyncService?> publish,
        Func<IReadOnlyList<StoredConversation>> catalog, Func<StoredConversation, string?> taskSource) =>
        new(this, this, ConversationList,
        () => PeerNavigation.Owns(_settingsDestination, _managementParent) ? _settingsPage : null, () => OnStoreChanged(""),
        navigation => new(this, navigation, () => _remoteServices.NewChatPolicy,
            _remoteServices.CreatePeerService, publish, catalog),
        (session, refresh) => new(session, this, ComposerHost, () => _dialogs.Current,
            () => ComposerLocked, IsSubmitting, taskSource, () => _capsules.AgentParent ?? _conversationId,
            () => SelectConversation(null), () => ReloadAsync(), refresh));

    private (ConversationDrawer, DrawerDialogs) CreateDrawer(IConversationDrawer actions, ITitleSettings titleSettings)
    {
        string Selected() => _capsules.AgentParent ?? _conversationId;
        DrawerPage Current() => new(_catalog, Selected(), _conversationSearchExpanded, ReducedMotion,
            _loadingConversation || ConversationSwitching);
        var view = new DrawerView(this, ConversationList, DrawerScroll, ConversationSearch, SearchEmpty, Current);
        var titles = new DrawerTitles(actions.GenerateChatTitleAsync, () => titleSettings.TitleNotifications, Notice,
            () => titleSettings.AutoGenerateTitle);
        var commands = new DrawerCommands(actions.ToggleChatPinAsync,
            (chat, title) => actions.RenameChatAsync(chat, title), actions.DeleteConversationTreeAsync,
            IsSubmitting, Selected, () => SelectConversation(null), () => ReloadAsync(), Notice);
        var dialogs = new DrawerDialogs(view, _dialogs, _menus, () => PeerChats, commands, titles,
            (EditGeometry, DeleteGeometry),
            change => CoverConversationMutationAsync(change, CoverLayoutSample));
        var history = new DrawerHistory(view, actions.SearchDrawerMessages, SelectConversation, CloseDrawer, Notice);
        void ViewportChanged()
        {
            _peerNavigation.RefreshRows();
            if (_moreMenu is { } menu && !menu.HasAttachedAnchor) menu.Close();
        }
        var drawer = new ConversationDrawer(view, history, SelectConversation, dialogs.OpenMenu,
            _prompts.Indicator, ViewportChanged, _drawerEdge.Update);
        return (drawer, dialogs);
    }

    private (VoiceControls, VoiceReadActions) CreateVoiceControls(IVoiceProfiles profiles,
        ISpeechService speech, Action<string?, string?> setVoiceCall, VoiceDevices? voiceDevices)
    {
        VoicePage Current() => new(
            new(ComposerHost.Session, _models.Presented, QueueHost.HasItems, string.IsNullOrWhiteSpace(DraftInput.Text)),
            _conversationId, _graph?.Runs.FirstOrDefault(run => run.IsLive)?.Id, ComposerLocked,
            ConversationSwitching || _models.Selecting || _loadingConversation,
            _configuration != null, _closingRuntime, _windowClosed);
        var call = new VoiceConversation(Current, () => _panels.FillerAudio,
            setVoiceCall, id => _notifications?.Clear(id),
            (id, run) => QueueHost.Observe(id).StopAsync(run),
            () => ReloadAsync(), SubmitComposerAsync);
        var controls = new VoiceControls(this, profiles, speech, call, () => ReducedMotion,
            UpdateCommands, Notice);
        controls.StopPreview += _panels.StopPreview;
        controls.CallBar.BindDevices(voiceDevices, (button, entries) => OpenMessageMenu(button, entries));
        controls.CallBar.Attach += ShowAttachmentMenu;
        controls.CallBar.Menu += (button, items) => OpenMessageMenu(button, items, above: true);
        var reading = new VoiceReadActions(controls.Reader, _mounted, () => _windowClosed || _closingRuntime,
            () => ReducedMotion, () => _selectionEpoch, CurrentPage, UpdateMessageActions,
            (name, label, glyph) => MessageButton(name, label, glyph));
        controls.ReadChanged += reading.Refresh;
        return (controls, reading);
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
            var task = _taskNavigation.Find(_capsules.TaskSource);
            SelectConversation(null);
            OpenSection(true);
            if (task != null) _taskNavigation.Edit(task);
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
            _preferences.PinDrawer(_drawerPinned);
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
        if (_media.Viewer is not null) { e.Handled = true; return; }
        // A dialog or menu owns input while open. Consume only Escape here: marking a printable
        // key handled would make Avalonia drop its WM_CHAR and swallow the typed character.
        if (_dialogs.Current is not null || _moreMenu is not null) { if (e.Key == Key.Escape) e.Handled = true; return; }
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
        _scrollFeedback.Update();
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
        _voice.Stop();
        _moreMenu?.Close();
        _models.Draft = null;
        _ = _models.LoadChatModelAsync(conversation?.ModelId);
        QueueHost.Disconnect();
        if (conversation != null) QueueHost.Observe(_conversationId);
        UpdateChatTitle();
        ComposerHost.Mount(conversation?.Id ?? "new-chat");
        RenderGraph();
        _capsules.Refresh();
        _prompts.Render();
        MessageScroll.Offset = default;
        _drawer.Render();
        if (ClientSize.Width <= 960) CloseDrawer();
    }

    private static SearchableTextBlock Body(string text) => new()
    {
        Text = text, Classes = { "body" }
    };
}
