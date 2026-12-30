using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal static class SettingsControls
{
    public const string ServerIcon = RoundedIcons.Dns;
    public const string AddIcon = RoundedIcons.Add;
    public const string RefreshIcon = RoundedIcons.Refresh;
    public static MaterialIcon Glyph(string path, double size = 24)
    {
        var icon = new MaterialIcon { Width = size, Height = size, Data = StreamGeometry.Parse(path) };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Muted"));
        return icon;
    }
    public static Button More(string label) =>
        MaterialControls.IconButton(null, label, Glyph(RoundedIcons.MoreVert, 18), 40);

    public static Button Action(string path, string label)
    {
        return MaterialControls.IconButton(null, label, Glyph(path), 44);
    }
    public static Button Row(string path, Control label, Control? trailing = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto"), ColumnSpacing = 16, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(Glyph(path));
        Grid.SetColumn(label, 1); grid.Children.Add(label);
        if (trailing is not null) { Grid.SetColumn(trailing, 2); grid.Children.Add(trailing); }
        return new MaterialButton { Content = grid, MinHeight = 72, Padding = new Thickness(16, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Classes = { "settingsRow" } };
    }
}
