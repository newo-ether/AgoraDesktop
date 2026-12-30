using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class McpPresentation
{
    public static async Task RefreshMcpPageAsync(McpServerCatalog settings, IToolSettingsHost surface, McpServerEntry? entry = null)
    {
        try
        {
            if (entry is null) await settings.RefreshAllAsync();
            else await settings.RefreshAsync(entry);
            if (!surface.Closing) surface.ToolsChanged();
        }
        catch (Exception e) { if (!surface.Closing) surface.Notice(Get(e.Message)); }
    }

    public static Control McpEmpty(string name, string title, string summary, string icon)
    {
        var row = Page.Row(name, Get(title), Get(summary), icon, () => { });
        row.Bind(Button.ForegroundProperty, row.GetResourceObservable("Muted"));
        if (row.Content is Grid grid && grid.Children[0] is MaterialIcon glyph)
            glyph.Bind(MaterialIcon.ForegroundProperty, glyph.GetResourceObservable("Muted"));
        row.Focusable = false;
        row.IsHitTestVisible = false;
        return row;
    }

    public static string McpEnabledCount(int count) => Get("%1$d tools enabled").Replace("%1$d", count.ToString());

    public static (string Title, string Ink, double Alpha) McpStatus(string? state) => state switch
    {
        "connecting" => (Get("Connecting…"), "Primary", .55),
        "connected" => (Get("Connected"), "Primary", 1),
        "error" => (Get("Connection error"), "Error", 1),
        _ => (Get("Idle"), "Muted", .38)
    };
}
