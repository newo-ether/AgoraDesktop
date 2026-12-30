using System.Threading.Tasks;
using Agora.Runtime;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;
using Avalonia.Input;
using Avalonia.VisualTree;
using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _conversationSearchExpanded;
    private bool _drawerPinned = true;
    private bool? _previousWide;

    private bool ReducedMotion
    {
        get
        {
            var settings = _runtime.Settings.Read().Element;
            return settings.TryGetProperty("reduceMotion", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;
        }
    }

    internal bool FeedbackReducedMotion => ReducedMotion;


    private ThreadSearchPresenter _search = null!;
    internal Rect HtmlChatBounds()
    {
        double top = TopBar.TranslatePoint(new Point(0, TopBar.Bounds.Height), this)?.Y ?? 60;
        double bottom = ComposerHost.TranslatePoint(default, this)?.Y ?? ClientSize.Height;
        foreach (var item in new Control[] { InteractionHost, ScrollBottomSlot, Snackbar })
            if (item.IsEffectivelyVisible && item.Opacity > 0 && item.TranslatePoint(default, this) is { } point)
                bottom = Math.Min(bottom, point.Y);
        return new Rect(0, top, ClientSize.Width, Math.Max(0, bottom - top));
    }

    internal bool HtmlOccluded => (ActiveOverlay != null && ActiveOverlay != _moreMenu) || ConversationSwitching;
    internal bool HtmlMenuVisible => _moreMenu != null || _viewport?.ReadingOverlayVisible == true;
    internal void HtmlExportFailed() => Notice(UiText.Get("Could not export HTML"));

    internal void OpenHtmlMenu(Control anchor, Action? reload, string value) =>
        _htmlActions.OpenMenu(anchor, reload, value);

    internal Task CopyHtmlFileAsync(string value) => _htmlActions.CopyHtmlFileAsync(value);

    private void InitializeShellPresentation()
    {
        var settings = _runtime.Settings.Read().Element;
        _drawerPinned = !settings.TryGetProperty("drawerPinned", out var pinned) || pinned.GetBoolean();
        TopBlur.IsVisible = !settings.TryGetProperty("blurEffectsEnabled", out var blur) || blur.ValueKind == System.Text.Json.JsonValueKind.True;
        DrawerSearchSurface.SizeChanged += (_, _) =>
        {
            if (!_conversationSearchExpanded && DrawerSearchSurface.Bounds.Width <= 56.01) DrawerTitle.IsVisible = true;
        };
        TasksGlyph.Data = Avalonia.Media.StreamGeometry.Parse(RoundedIcons.Repeat);
        ConfigureShellMotion();
        TitleCapsule.Initialize(TitleContent, TitleLabels, TitlePresentation, ConversationTitle, ConversationSubtitle);
        ConversationList.KeyDown += NavigateDrawer;
        var transition = new TopBarTransition(Chat, TopBar);
        Closed += (_, _) => transition.Dispose();
        InitializeScrollPresentation();
        _search = new(TopBar, MoreButton, ComposerHost, MessageScroll,
            transition, _mounted, _viewport, _messageScrollMotion!, () => _path,
            () => _windowClosed || _closingRuntime, () => ConversationSwitching, () => ReducedMotion);
        InitializeConversationCover();
        MessageScroll.ScrollChanged += (_, _) => TrackScrollBottom();
        InteractionHost.LiftChanged += PositionComposerLayers;
    }

    private void ConfigureShellMotion()
    {
        ComposerTravel.SetReducedMotion(ReducedMotion);
        QueueHost.SetReducedMotion(ReducedMotion);
        DrawerSearchSurface.Transitions = ReducedMotion ? null : new Transitions { new DoubleTransition {
            Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(400), Easing = MotionClock.Standard } };
        DrawerTitle.Transitions = ReducedMotion ? null : new Transitions { new DoubleTransition {
            Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) } };
        Drawer.Transitions = ReducedMotion ? null : new Transitions { new ThicknessTransition {
            Property = MarginProperty, Duration = TimeSpan.FromMilliseconds(300), Easing = MotionClock.LinearOutSlowIn } };
        Chat.Transitions = ReducedMotion ? null : new Transitions { new ThicknessTransition {
            Property = MarginProperty, Duration = TimeSpan.FromMilliseconds(300), Easing = MotionClock.LinearOutSlowIn } };
    }

    private void ToggleConversationSearch(object? sender, RoutedEventArgs e) => SetConversationSearch(!_conversationSearchExpanded);
    private void ClearConversationSearchClick(object? sender, RoutedEventArgs e)
    {
        ConversationSearch.Text = "";
        ConversationSearch.Focus();
    }
    private void SetConversationSearch(bool expanded)
    {
        _conversationSearchExpanded = expanded;
        DrawerTitle.IsVisible = true;
        DrawerTitle.IsHitTestVisible = !expanded;
        Avalonia.Automation.AutomationProperties.SetAccessibilityView(DrawerTitle, expanded
            ? Avalonia.Automation.AccessibilityView.Raw : Avalonia.Automation.AccessibilityView.Default);
        DrawerTitle.Opacity = expanded ? 0 : 1;
        DrawerSearchGlyph.Data = Avalonia.Media.StreamGeometry.Parse(expanded
            ? "M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.41-1.41L7.83 13H20v-2z"
            : "M15.5 14h-.79l-.28-.27A6.5 6.5 0 1 0 13.73 14.43l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z");
        ConversationSearch.IsVisible = expanded;
        ClearConversationSearch.IsVisible = expanded && !string.IsNullOrEmpty(ConversationSearch.Text);
        if (expanded) DrawerSearchSurface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal8"));
        else { DrawerSearchSurface.Background = Avalonia.Media.Brushes.Transparent; ConversationSearch.Text = ""; }
        DrawerSearchSurface.Padding = new Thickness(0, 0, expanded ? 14 : 0, 0);
        ResizeConversationSearch();
        if (expanded) ConversationSearch.Focus(); else DrawerSearchToggle.Focus();
    }
    private void ResizeConversationSearch()
    {
        DrawerSearchSurface.Width = _conversationSearchExpanded ? Math.Max(56, Drawer.Width - 32) : 56;
    }

    private readonly DesktopChatAlerts? _notifications;

    private bool ReadingChat(string id) => IsVisible && IsActive && WindowState != WindowState.Minimized &&
        _conversationId == id && _settingsNavigation == null;

    private void ClearVisibleNotification()
    {
        if (!_windowClosed && ReadingChat(_conversationId)) _notifications?.Clear(_conversationId);
    }

    private void OnReplyFinished(ChatReply reply)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_windowClosed || _closingRuntime) return;
            try
            {
                var (id, first, status, _, inCallAtCompletion) = reply;
                var classification = await _presentation.ClassifyReplyAsync(reply);
                if (_windowClosed || _closingRuntime || classification is not { } task) return;
                bool completed = status == RunStatus.Completed;
                if (first && completed && _runtime.AutoGenerateTitle)
                    _ = GenerateDrawerTitleAsync(id, automatic: true);
                _notifications?.Completed(id, task, completed, inCallAtCompletion);
            }
            catch (Exception) when (_windowClosed || _closingRuntime) { }
            catch (Exception) { Notice(Get("Storage unavailable")); }
        });
    }

    private void RenderNotifications()
    {
        if (_settingsPage is not { } page || _settingsDestination != "notifications") return;
        page.Body.Children.Clear();
        Control Toggle(string name, string title, string summary, string icon, SettingToggle preference, bool task) =>
            SettingsChanges.Switch(name, title, summary, icon, preference, this, page, () =>
            {
                if (!preference.Enabled) _notifications?.Mute(task);
            }, independentSwitch: true);
        page.Body.Children.Add(Page.Group("Notify me about",
            Toggle("SettingnotifyReplies", "Local chats", "Approvals, questions and responses in chats on this device",
                SettingsSymbols.ChatBubbleOutline, _runtime.Settings.ReplyNotifications(), task: false),
            Toggle("SettingnotifyTasks", "Tasks", "Alerts from scheduled tasks and loops", RoundedIcons.Repeat,
                _runtime.Settings.TaskNotifications(), task: true)));
    }

    // A modal owns input only. Keep the underlying controls in their actual command
    // states, including changes arriving from a stream while the modal is open.
    private Control? ActiveOverlay
    {
        get
        {
            if (_attachmentViewer is not null) return _attachmentViewer;
            if (_moreMenu is not null) return _moreMenu;
            if (_pageDialog is not null) return _pageDialog;
            if (_settingsShell is not null) return _settingsShell;
            if (DetailLayer.IsVisible) return DetailLayer;
            return Scrim.IsVisible ? Drawer : null;
        }
    }

    private bool OutsideInputLayer(object? target)
    {
        if (target is not Visual visual) return false;
        if (ActiveOverlay is { } layer) return !ReferenceEquals(layer, visual) && !layer.IsVisualAncestorOf(visual);
        return !_drawerOpen && Drawer.IsVisualAncestorOf(visual);
    }

    private void InitializeOverlayInput()
    {
        KeyboardNavigation.SetTabNavigation(DetailLayer, KeyboardNavigationMode.Cycle);
        AddHandler(GettingFocusEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.NewFocusedElement)) e.TryCancel();
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        // The old focus can survive until a newly mounted dialog gets its first layout.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.Source)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) =>
        {
            if (OutsideInputLayer(e.Source)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void UpdateOverlayInput()
    {
        var layer = ActiveOverlay;
        Chat.IsHitTestVisible = layer is null;
        Drawer.IsHitTestVisible = _drawerOpen && (layer is null || layer == Drawer);
        KeyboardNavigation.SetTabNavigation(Drawer, !_drawerOpen ? KeyboardNavigationMode.None :
            layer == Drawer ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
        DetailLayer.IsHitTestVisible = layer == DetailLayer;
        if (_settingsShell is { } settings)
        {
            KeyboardNavigation.SetTabNavigation(settings, KeyboardNavigationMode.Cycle);
            settings.IsHitTestVisible = layer == settings;
        }
        if (_pageDialog is { } dialog) dialog.IsHitTestVisible = layer == dialog;
    }
}
