using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

public partial class MainWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly Dictionary<string, string> _drafts = new();
    private IReadOnlyList<StoredConversation> _conversations = Array.Empty<StoredConversation>();
    private DurableGraphSnapshot? _graph;
    private string _conversationId = Guid.NewGuid().ToString("N");
    private bool _drawerOpen = true;
    private readonly HashSet<string> _submitting = new();
    private long _selectionEpoch;
    private OpenAiChatConfiguration? _configuration => _chatModels.Configuration;
    private bool _windowClosed;

    public MainWindow() : this(new DesktopRuntime(DesktopDataPaths.ForCurrentUser(), providerVault: new WindowsProviderKeyVault())) { }

    public MainWindow(DesktopRuntime runtime)
    {
        _runtime = runtime;
        runtime.InitializeDefaultSystemPrompt();
        UiText.Initialize(runtime);
        InitializeComponent();
        ApplyLanguage();
        AddHandler(PointerPressedEvent, ClearTextFocusOutside, RoutingStrategies.Tunnel, handledEventsToo: true);
        WindowsFrame.Attach(this);
        Closed += (_, _) =>
        {
            _windowClosed = true;
            DetachQueue();
            _titleStop.Cancel(); _titleStop.Dispose();
            _modelSyncStop.Cancel();
            _modelSyncStop.Dispose();
            _runtime.Store.Changed -= OnStoreChanged;
            _runtime.AgentActivityChanged -= OnStoreChanged;
            _runtime.ShellConfirmation.Changed -= ShellInteractionChanged;
            _runtime.Questions.Changed -= ShellInteractionChanged;
        };
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        ConversationSearch.TextChanging += (_, _) =>
        {
            ClearConversationSearch.IsVisible = _conversationSearchExpanded && !string.IsNullOrEmpty(ConversationSearch.Text);
            RenderConversations();
        };
        InitializeOverlayInput();
        InitializeShellPresentation();
        InitializeAppearance();
        InitializeComposer();
        InitializeComposerAttachments();
        InitializeContextPresentation();
        InitializeWelcome();
        _chatFrameTransition = new WebChatFrameTransition(ChatBody, Welcome, MessageScroll);
        Closed += (_, _) => _chatFrameTransition.Dispose();
        InitializeDetails();
        RestoreActiveProvider();
        DraftInput.TextChanging += (_, _) =>
        {
            _drafts[_conversationId] = DraftInput.Text ?? "";
            if (!_loadingDraft) _runtime.WriteComposerText(_draftOwner,DraftInput.Text ?? "");
            UpdateCommands();
        };
        SizeChanged += (_, _) => UpdateDrawer();
        KeyDown += HandleKey;
        _runtime.Store.Changed += OnStoreChanged;
        _runtime.AgentActivityChanged += OnStoreChanged;
        _runtime.ShellConfirmation.Changed += ShellInteractionChanged;
        _runtime.Questions.Changed += ShellInteractionChanged;
        Opened += async (_, _) => await ReloadAsync();
        SelectConversation(null);
        UpdateDrawer();
    }

    private void ClearTextFocusOutside(object? sender, PointerPressedEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is not TextBox input || e.Source is not Visual source) return;
        if (source == input || input.IsVisualAncestorOf(source)) return;
        FocusManager.Focus(null);
    }

    private void OpenSettings(object? sender, RoutedEventArgs e) => ShowSettings();

    private void ToggleDrawer(object? sender, RoutedEventArgs e)
    {
        if (_agentParent != null && _conversations.FirstOrDefault(c => c.Id == _agentParent) is { } parent)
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
        if (_pageDialog is not null || _moreMenu is not null) { e.Handled = true; return; }
        if (_settingsShell is not null)
        {
            if (e.Key == Key.Escape)
            {
                if (_settingsDestination is "provider-editor" or "provider-add" ||
                    (_settingsDestination == "management-editor" && _managementParent == "tasks"))
                    _settingsPage?.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (_settingsDestination == "management-editor") NavigateSettings(_managementParent);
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
            if (conversation.Id != _conversationId || ConversationSwitching) _ = OpenConversationAsync(conversation);
            return;
        }
        _conversationCover?.Cancel();
        ApplyConversationSelection(null);
    }

    private void ApplyConversationSelection(StoredConversation? conversation)
    {
        DismissThreadSearch();
        _branchVisual?.Presented.TrySetResult(false);
        _branchVisual = null;
        _messageScrollMotion?.Release();
        _loadingConversation = conversation is not null;
        _conversationId = conversation?.Id ?? Guid.NewGuid().ToString("N");
        _graph = null;
        _selectionEpoch++;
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

    private Control RenderMessage(PreviewMessage message)
    {
        if (message.IsUser)
        {
            var bubble = new Border
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                MaxWidth = 560, MinWidth = 54, MinHeight = 54,
                CornerRadius = new CornerRadius(27, 27, 6, 27),
                Padding = new Thickness(15), Margin = new Thickness(0, 8),
                Child = Body(message.Text)
            };
            bubble.Bind(BackgroundProperty, this.GetResourceObservable("Selection"));
            bubble.Child.Bind(ForegroundProperty, this.GetResourceObservable("OnSelection"));
            return bubble;
        }

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(0, 16, 0, 12) };
        if (message.Thought is not null)
            content.Children.Add(Summary(message.Thought));
        if (message.Tool is not null)
            content.Children.Add(Summary(message.Tool));
        if (message.Heading is not null)
        {
            var heading = Body(message.Heading);
            heading.FontSize = 21;
            heading.FontWeight = FontWeight.SemiBold;
            content.Children.Add(heading);
        }
        content.Children.Add(Body(message.Text));
        if (message.Code is not null)
        {
            var code = Body(message.Code);
            code.TextWrapping = TextWrapping.NoWrap;
            code.FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono");
            code.FontSize = 13;
            var block = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(16),
                Child = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = code
                }
            };
            block.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
            content.Children.Add(block);
        }
        return content;
    }

    private static WebSearchText Body(string text) => new()
    {
        Text = text, Classes = { "body" }
    };

    private Control Summary(string text)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(12, 8)
        };
        label.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var row = new Border { CornerRadius = new CornerRadius(18), Child = label };
        row.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
        return row;
    }
}
