using Avalonia.Automation;
using Avalonia.Threading;
using static AgoraDesktop.UiText;
using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    internal Agora.Execution.DesktopAppearanceOptions MarkdownOptions { get; private set; } = new();

    private void InitializeAppearance()
    {
        PropertyChanged += (_, change) => { if (change.Property == ActualThemeVariantProperty) ApplyPalette(); };
        ApplyAppearance(false);
    }

    private void ApplyAppearance(bool refreshMessages = true)
    {
        var options = MarkdownOptions = _runtime.ReadAppearanceOptions();
        RequestedThemeVariant = options.ThemeMode switch { "LIGHT" => ThemeVariant.Light, "DARK" => ThemeVariant.Dark, _ => ThemeVariant.Default };
        ApplyPalette(); TopBlur.IsVisible = options.Blur;
        _messageScrollMotion?.SetStickToBottom(options.StickToBottom);
        ConfigureShellMotion();
        foreach (var row in ConversationList.Children.OfType<ConversationRow>()) row.SetReducedMotion(options.ReduceMotion);
        foreach (var markdown in this.GetVisualDescendants().OfType<MarkdownView>())
            markdown.SetDisplayOptions(options);
        if (!refreshMessages || _graph is null) return;
        foreach (var cached in _mounted.Rows.Values.ToArray())
        {
            var flags = _mounted.FlagsFor(cached.Row.Id);
            cached.Control.Child = null; cached.Control.Child = MessageRow(cached.Row, flags.Continuation, flags.TurnTail);
        }
        _search.Paint(); ApplyContextRollout();
    }

    private void ApplyPalette()
    {
        var options = _runtime.ReadAppearanceOptions(); bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var colors = DesktopPalette.Read(options.ColorScheme, options.SchemeStyle, dark);
        for (int index = 0; index < DesktopPalette.RoleNames.Count; index++) Resources[DesktopPalette.RoleNames[index]] = new SolidColorBrush(colors[index]);
        Color surface = options.Amoled ? dark ? Colors.Black : Colors.White : colors[0], ink = colors[1], muted = colors[2], primary = colors[3], variant = colors[7], error = colors[17];
        _runtime.PublishWebUiTheme(DesktopWebUiTheme.BuildCss(colors, surface, dark) + MarkdownView.CodeCss(options.CodeBlockFontSizeSp));
        void Brush(string name, Color color) => Resources[name] = new SolidColorBrush(color);
        Color Alpha(Color color, double opacity) => Color.FromArgb((byte)Math.Round(255 * opacity), color.R, color.G, color.B);
        Color Mix(Color color, Color background, double ratio) => Color.FromRgb((byte)Math.Round(color.R * ratio + background.R * (1 - ratio)),
            (byte)Math.Round(color.G * ratio + background.G * (1 - ratio)), (byte)Math.Round(color.B * ratio + background.B * (1 - ratio)));
        DesktopPlatform.Current.SetCaption(this, surface);
        Brush("Surface", surface); Resources["SurfaceColor"] = surface;
        Brush("OnError", dark ? Color.Parse("#690005") : Colors.White);
        Brush("ErrorContainer", Color.Parse(dark ? "#93000A" : "#FFDAD6"));
        Brush("OnErrorContainer", Color.Parse(dark ? "#FFDAD6" : "#410002"));
        Resources["TopSurface98"] = Alpha(surface, .98); Resources["TopSurface80"] = Alpha(surface, .8);
        Resources["TopSurfaceClear"] = Alpha(surface, 0);
        foreach (var (name, alpha) in new[] { ("Tonal1", .051), ("Tonal2", .069), ("Tonal4", .092), ("Tonal6", .108), ("Tonal8", .119) }) Brush(name, Mix(primary, surface, alpha));
        var tonal = Mix(primary, surface, .069); Resources["Tonal2Color"] = tonal;
        Resources["ComposerExpandBackground"] = new RadialGradientBrush { Center = RelativePoint.Center, GradientOrigin = RelativePoint.Center,
            GradientStops = new GradientStops { new(tonal, 0), new(Alpha(tonal, .5), .5), new(Alpha(tonal, 0), 1) } };
        foreach (var (name, alpha) in new[] { ("SubtitleInk", .7), ("ActionInk", .6), ("DisabledActionInk", .3), ("DisclosureInk", .5), ("HandleInk", .3), ("FaintInk", .55), ("Hover", .08), ("DisabledMenuIcon", .38), ("CompactErrorInk", .8), ("PlaceholderInk", .6), ("EmptyIconInk", .4), ("StarIdleInk", .35) }) Brush(name, Alpha(muted, alpha));
        foreach (var (name, alpha) in new[] { ("InvalidModelInk", .5), ("DisabledInk", .38), ("DisabledFill", .12), ("ChoiceOutline", .55), ("TableSurface", .02) }) Brush(name, Alpha(ink, alpha));
        Brush("BranchSurface", Alpha(variant, .5)); Brush("DetailRowFill", Alpha(variant, .25)); Brush("CompactErrorFill", Alpha(variant, .4));
        Brush("CardInk", Alpha(primary, .7)); Brush("DisabledErrorInk", Alpha(error, .38));
        Brush("ExpandInk", Alpha(primary, .9)); Brush("SoftPrimaryInk", Alpha(primary, .6));
    }

    private void ApplyLanguage()
    {
        UpdateWelcomeLanguage();
        DrawerTasksLabel.Text = Get("Tasks");
        DrawerNewChatLabel.Text = Get("New Chat");
        DrawerSettingsLabel.Text = Get("Settings");
        AutomationProperties.SetName(SettingsButton, Get("Settings"));
        AutomationProperties.SetName(NewChatButton, Get("New Chat"));
        SearchEmpty.Text = Get("No conversations");
        DraftInput.PlaceholderText = Get("Ask Agora anything...");
        ConversationSearch.PlaceholderText = Get("Search");
        AutomationProperties.SetName(LoopStop, Get("Stop loop"));
        AutomationProperties.SetName(DrawerToggle, Get("Conversations"));
        AutomationProperties.SetName(MoreButton, Get("More"));
        AutomationProperties.SetName(ScrollBottomButton, Get("Scroll to bottom"));
        AutomationProperties.SetName(DraftInput, Get("Message draft"));
        AutomationProperties.SetName(ExpandComposer, Get("Expand composer"));
        AutomationProperties.SetName(AttachButton, Get("Attach File"));
        AutomationProperties.SetName(ModelButton, Get("Select Model"));
        AutomationProperties.SetName(ContextButton, _context.Usage is { } usage
            ? UiText.Detail(Get("Context"), UiText.ContextLabel(usage)) : Get("Context"));
        AutomationProperties.SetName(SendButton, Get(ComposerHost.SendAction));
        AutomationProperties.SetName(ToolsButton, Get("Tools"));
        AutomationProperties.SetName(VoiceMic, Get("Voice input"));
        AutomationProperties.SetName(CollapseComposer, Get("Collapse composer"));
        AutomationProperties.SetName(DrawerSearchToggle, Get("Search Conversations"));
        AutomationProperties.SetName(ConversationSearch, Get("Search Conversations"));
        AutomationProperties.SetName(ClearConversationSearch, Get("Clear search"));
        AutomationProperties.SetName(DetailHandle, Get("Expand details"));
        AutomationProperties.SetName(DetailBack, Get("Back"));
        AutomationProperties.SetName(CloseDetails, Get("Close"));
    }

    private void RebuildLanguagePage(Vector offset)
    {
        if (_settingsShell == null || _closingRuntime || _windowClosed) return;
        UiText.Initialize(_runtime);
        ApplyLanguage();
        RenderConversations();
        UpdateChatTitle();
        _loopBackdrop.UpdateLoopCountdown();
        RefreshChatModel(_models.Presented);
        _settingsNavigation?.Close();
        UnmountSettings(_settingsShell);
        OpenSection(false, "language", preserveFocus: true);
        var current = _settingsPage;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closingRuntime || _windowClosed || current == null || _settingsPage != current) return;
            current.Viewport.Offset = offset;
            current.GetVisualDescendants().OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true)?.Focus();
        }, DispatcherPriority.Loaded);
    }
}
