using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class WindowAppearance(
    Window host, Func<DesktopAppearanceOptions> read, Action<string> publish,
    Action<bool> stickToBottom, Action configureMotion, Action refreshRows)
{
    internal DesktopAppearanceOptions Options { get; private set; } = new();

    internal void Initialize()
    {
        host.PropertyChanged += ThemeChanged;
        host.Closed += (_, _) => host.PropertyChanged -= ThemeChanged;
        Apply(false);
    }

    private void ThemeChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == Window.ActualThemeVariantProperty) ApplyPalette();
    }

    internal void Apply(bool refreshMessages = true)
    {
        var options = Options = read();
        host.RequestedThemeVariant = options.ThemeMode switch
        {
            "LIGHT" => ThemeVariant.Light,
            "DARK" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ApplyPalette();
        host.FindControl<Control>("TopBlur")!.IsVisible = options.Blur;
        stickToBottom(options.StickToBottom);
        configureMotion();
        foreach (var row in host.FindControl<DrawerList>("ConversationList")!.Children.OfType<ConversationRow>())
            row.SetReducedMotion(options.ReduceMotion);
        foreach (var markdown in host.GetVisualDescendants().OfType<MarkdownView>())
            markdown.SetDisplayOptions(options);
        if (refreshMessages) refreshRows();
    }

    private void ApplyPalette()
    {
        var options = read(); bool dark = host.ActualThemeVariant == ThemeVariant.Dark;
        var colors = DesktopPalette.Read(options.ColorScheme, options.SchemeStyle, dark);
        for (int index = 0; index < DesktopPalette.RoleNames.Count; index++) host.Resources[DesktopPalette.RoleNames[index]] = new SolidColorBrush(colors[index]);
        Color surface = options.Amoled ? dark ? Colors.Black : Colors.White : colors[0], ink = colors[1], muted = colors[2], primary = colors[3], variant = colors[7], error = colors[17];
        publish(DesktopWebUiTheme.BuildCss(colors, surface, dark) + MarkdownView.CodeCss(options.CodeBlockFontSizeSp));
        void Brush(string name, Color color) => host.Resources[name] = new SolidColorBrush(color);
        Color Alpha(Color color, double opacity) => Color.FromArgb((byte)Math.Round(255 * opacity), color.R, color.G, color.B);
        Color Mix(Color color, Color background, double ratio) => Color.FromRgb((byte)Math.Round(color.R * ratio + background.R * (1 - ratio)),
            (byte)Math.Round(color.G * ratio + background.G * (1 - ratio)), (byte)Math.Round(color.B * ratio + background.B * (1 - ratio)));
        DesktopPlatform.Current.SetCaption(host, surface);
        Brush("Surface", surface); host.Resources["SurfaceColor"] = surface;
        Brush("OnError", dark ? Color.Parse("#690005") : Colors.White);
        Brush("ErrorContainer", Color.Parse(dark ? "#93000A" : "#FFDAD6"));
        Brush("OnErrorContainer", Color.Parse(dark ? "#FFDAD6" : "#410002"));
        host.Resources["TopSurface98"] = Alpha(surface, .98); host.Resources["TopSurface80"] = Alpha(surface, .8);
        host.Resources["TopSurfaceClear"] = Alpha(surface, 0);
        foreach (var (name, alpha) in new[] { ("Tonal1", .051), ("Tonal2", .069), ("Tonal4", .092), ("Tonal6", .108), ("Tonal8", .119) }) Brush(name, Mix(primary, surface, alpha));
        var tonal = Mix(primary, surface, .069); host.Resources["Tonal2Color"] = tonal;
        host.Resources["ComposerExpandBackground"] = new RadialGradientBrush { Center = RelativePoint.Center, GradientOrigin = RelativePoint.Center,
            GradientStops = new GradientStops { new(tonal, 0), new(Alpha(tonal, .5), .5), new(Alpha(tonal, 0), 1) } };
        foreach (var (name, alpha) in new[] { ("SubtitleInk", .7), ("ActionInk", .6), ("DisabledActionInk", .3), ("DisclosureInk", .5), ("HandleInk", .3), ("FaintInk", .55), ("Hover", .08), ("DisabledMenuIcon", .38), ("CompactErrorInk", .8), ("PlaceholderInk", .6), ("EmptyIconInk", .4), ("StarIdleInk", .35) }) Brush(name, Alpha(muted, alpha));
        foreach (var (name, alpha) in new[] { ("InvalidModelInk", .5), ("DisabledInk", .38), ("DisabledFill", .12), ("ChoiceOutline", .55), ("TableSurface", .02) }) Brush(name, Alpha(ink, alpha));
        Brush("BranchSurface", Alpha(variant, .5)); Brush("DetailRowFill", Alpha(variant, .25)); Brush("CompactErrorFill", Alpha(variant, .4));
        Brush("CardInk", Alpha(primary, .7)); Brush("DisabledErrorInk", Alpha(error, .38));
        Brush("ExpandInk", Alpha(primary, .9)); Brush("SoftPrimaryInk", Alpha(primary, .6));
    }
}
