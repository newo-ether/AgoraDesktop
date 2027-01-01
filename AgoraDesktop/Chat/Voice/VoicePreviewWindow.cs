using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace AgoraDesktop;

internal static class VoicePreviewWindow
{
    internal const int Header = 64;
    internal static Color Role(Window owner, string name) =>
        owner.TryFindResource(name, owner.ActualThemeVariant, out var resource) && resource is ISolidColorBrush brush
            ? brush.Color
            : DesktopPalette.Read("NORDIC", "TONAL_SPOT", owner.ActualThemeVariant == ThemeVariant.Dark)
                [DesktopPalette.RoleNames.ToList().IndexOf(name)];

    internal static Window Create(Window owner, bool screen, TextBlock title, Control? content = null)
    {
        var preview = new Window
        {
            Width = 552, Height = 464, MinWidth = 372, MinHeight = 392,
            WindowDecorations = WindowDecorations.None, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = UiText.Get(screen ? "Share Screen" : "Live Camera"),
            FontFamily = new FontFamily("fonts:Agora#Mi Outfit")
        };
        title.Text = preview.Title;
        title.FontSize = 22;
        title.LineHeight = 28;
        title.FontWeight = FontWeight.Bold;
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var drag = new Border { Name = "VoicePreviewDrag", Background = Brushes.Transparent,
            Padding = new Thickness(24, 0, 8, 0), Child = title };
        drag.PointerPressed += (_, press) =>
        {
            if (press.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) preview.BeginMoveDrag(press);
        };
        var close = MaterialControls.IconButton("CloseVoicePreview", UiText.Get("Close"),
            new MaterialIcon { Data = StreamGeometry.Parse(ChatIcons.Close), Width = 22, Height = 22, Viewport = 24 }, 40);
        close.Click += (_, _) => preview.Close();
        close.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(close, 1);
        var header = new Grid { Height = Header, ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { drag, close } };
        var layout = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        if (content != null) { layout.LastChildFill = true; layout.Children.Add(content); }
        preview.Content = layout;
        void Theme(object? sender, EventArgs args)
        {
            preview.RequestedThemeVariant = owner.ActualThemeVariant;
            foreach (var key in new[] { "Surface", "OnSurface", "Muted", "Primary", "OnPrimary", "SurfaceContainer", "Error" })
                preview.Resources[key] = new SolidColorBrush(Role(owner, key));
            preview.Background = (IBrush)preview.Resources["Surface"]!;
            close.Foreground = title.Foreground = preview.Foreground = (IBrush)preview.Resources["OnSurface"]!;
            close.Background = (IBrush)preview.Resources["SurfaceContainer"]!;
        }
        Theme(null, EventArgs.Empty);
        owner.ActualThemeVariantChanged += Theme;
        preview.Closed += (_, _) => owner.ActualThemeVariantChanged -= Theme;
        return preview;
    }
}
