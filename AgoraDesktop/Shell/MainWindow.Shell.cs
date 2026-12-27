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

    internal void ShowNotice(string text) => Notice(text);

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
        _topBarTransition = new WebTopBarTransition(Chat, TopBar);
        Closed += (_, _) => _topBarTransition.Dispose();
        InitializeScrollPresentation();
        InitializeMessagePages();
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

    private void ScrollBottom(object? sender, RoutedEventArgs e) => SeekTailPage();
    private void UpdateScrollBottom()
    {
        if (ScrollBottomButton is null) return;
        double remaining = MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y;
        _bottomNear = !_messagePages.HasNewer && remaining <= (_bottomNear ? 96 : 48);
        SetScrollBottomVisible(!ConversationSwitching && string.IsNullOrWhiteSpace(_threadSearch?.Field.Text) && _graph is not null && _bottomHeading && !_bottomNear &&
            _messageScrollMotion?.OwnsMotion != true && !(_messageScrollMotion?.Pinned == true && _graph.Runs.Any(run => run.IsLive)));
        ScrollBottomSlot.Margin = new Thickness(0, 0, 0, ComposerHost.Bounds.Height + InteractionHost.Lift + 8);
        UpdateMessageMask();
    }
}
