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

public partial class MainWindow
{
    private void OpenMcpSettings(Page page, bool entering)
    {
        var refreshRows = new Dictionary<string, Action<McpServerConfiguration, McpServerSnapshot?>>(StringComparer.Ordinal);
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(page, _settingsPage)) return;
            RenderServers();
            RefreshContextUsage();
        });
        page.AttachedToVisualTree += (_, _) => _runtime.Mcp.Changed += Changed;
        page.DetachedFromVisualTree += (_, _) => _runtime.Mcp.Changed -= Changed;
        var enabled = Page.SwitchAsync("SettingsMcpEnabled", "Enable MCP Tools",
            "Allow the model to use tools from external MCP servers", WebChatIcons.Mcp, () => _runtime.McpToolsEnabled,
            async () =>
            {
                try
                {
                    var update = _runtime.SetMcpToolsEnabledAsync(!_runtime.McpToolsEnabled);
                    RenderServers();
                    RefreshContextUsage();
                    await update;
                }
                catch (Exception e) { Notice(e.Message); }
            });
        page.Body.Children.Add(Page.Group("MCP", enabled));
        void RenderServers()
        {
            var servers = _runtime.McpConfigurations;
            var snapshots = _runtime.Mcp.Snapshots.ToDictionary(s => s.Id, StringComparer.Ordinal);
            if (_runtime.McpToolsEnabled && page.Body.Children.Count > 1 &&
                refreshRows.Keys.SequenceEqual(servers.Select(s => s.Id)))
            {
                // Leave toggles and an open options menu mounted during registry updates.
                foreach (var server in servers) refreshRows[server.Id](server, snapshots.GetValueOrDefault(server.Id));
                return;
            }
            if (page.Body.Children.Count > 1) page.Body.Children.RemoveAt(1);
            refreshRows.Clear();
            if (!_runtime.McpToolsEnabled) return;
            var rows = new List<Control>();
            foreach (var server in servers)
            {
                rows.Add(McpServerRow(page, server, snapshots.GetValueOrDefault(server.Id), out var refresh));
                refreshRows.Add(server.Id, refresh);
            }
            if (rows.Count == 0)
                rows.Add(McpEmpty("SettingsNoMcp", "No MCP servers",
                    "Add a Streamable HTTP or SSE endpoint to make its tools available in conversations.", WebChatIcons.Mcp));
            rows.Add(Page.Add("SettingsAddMcp", "Add MCP Server", () => EditMcp(null)));
            page.Body.Children.Add(Page.Group("MCP Servers", rows.ToArray()));
        }

        RenderServers();
        if (entering && _runtime.McpToolsEnabled) _ = RefreshMcpPageAsync();
    }

    private async Task RefreshMcpPageAsync(string? id = null)
    {
        try
        {
            if (id is null) await _runtime.RefreshMcpAsync();
            else await _runtime.RefreshMcpServerAsync(id);
            RefreshContextUsage();
        }
        catch (Exception e) { Notice(e.Message); }
    }

    private static Control McpEmpty(string name, string title, string summary, string icon)
    {
        var row = Page.Row(name, Get(title), Get(summary), icon, () => { });
        row.Bind(Button.ForegroundProperty, row.GetResourceObservable("Muted"));
        if (row.Content is Grid grid && grid.Children[0] is WebIcon glyph)
            glyph.Bind(WebIcon.ForegroundProperty, glyph.GetResourceObservable("Muted"));
        row.Focusable = false;
        row.IsHitTestVisible = false;
        return row;
    }

    private static string McpEnabledCount(int count) => Get("%1$d tools enabled").Replace("%1$d", count.ToString());

    private static (string Title, string Ink, double Alpha) McpStatus(string? state) => state switch
    {
        "connecting" => (Get("Connecting…"), "Primary", .55),
        "connected" => (Get("Connected"), "Primary", 1),
        "error" => (Get("Connection error"), "Error", 1),
        _ => (Get("Idle"), "Muted", .38)
    };

    private Control McpServerRow(Page page, McpServerConfiguration server, McpServerSnapshot? snapshot,
        out Action<McpServerConfiguration, McpServerSnapshot?> refresh)
    {
        var state = McpStatus(server.Enabled ? snapshot?.Status : null);
        string name = string.IsNullOrWhiteSpace(server.Name) ? server.Endpoint?.ToString() ?? "" : server.Name;
        var toggle = MaterialControls.Switch("SettingsServerEnabled", name, server.Enabled, next =>
        {
            if (next && (server.RequiresHeaders && server.Headers.Count == 0 ||
                         server.RequiresEnvironment && server.Environment.Count == 0))
            {
                Notice(Get(server.Transport == McpTransport.Stdio ? "Session environment required" : "Session headers required"));
                EditMcp(server);
                return Task.FromResult(false);
            }
            try
            {
                var connection = _runtime.SaveMcpAsync(server.WithEnabled(next));
                _ = FinishMcpUpdateAsync(connection);
                return Task.FromResult(true);
            }
            catch (Exception failure) { Notice(failure.Message); return Task.FromResult(false); }
        }, true);
        var more = MaterialControls.IconButton("McpOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
        more.Click += (_, e) =>
        {
            e.Handled = true;
            OpenMessageMenu(more, [
                new WebMenuItem("McpRefresh", Get("Reconnect"), RoundedIcons.Refresh, () => _ = RefreshMcpPageAsync(server.Id)),
                new WebMenuItem("McpDelete", Get("Delete"), RoundedIcons.Delete,
                    () => _ = DeleteMcpAsync(page, server), Destructive: true)
            ]);
        };
        var actions = new StackPanel { Spacing = 2, Orientation = Orientation.Horizontal, Children = { toggle, more } };
        var row = Page.Row("SettingsMcpServer", name, McpEnabledCount(snapshot?.ToolCount ?? 0),
            WebChatIcons.Mcp, () => EditMcp(server), actions);
        row.Padding = new Thickness(16, 16, 6, 16);
        var content = (Grid)row.Content!;
        content.Children.OfType<WebIcon>().First().Bind(WebIcon.ForegroundProperty, row.GetResourceObservable("Muted"));
        var labels = content.Children.OfType<StackPanel>().First();
        var title = (TextBlock)labels.Children[0];
        title.MaxLines = 1; title.TextTrimming = TextTrimming.CharacterEllipsis;
        labels.Children.Remove(title);
        var dot = new Border
        {
            Name = "McpStatusDot", Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center, Opacity = state.Alpha
        };
        dot.Bind(Border.BackgroundProperty, row.GetResourceObservable(state.Ink));
        AutomationProperties.SetName(dot, state.Title);
        Grid.SetColumn(dot, 1);
        labels.Children.Insert(0, new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,8"), ColumnSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left, Children = { title, dot }
        });
        refresh = (updated, current) =>
        {
            server = updated;
            var currentState = McpStatus(server.Enabled ? current?.Status : null);
            title.Text = server.Name;
            ((TextBlock)labels.Children[1]).Text = McpEnabledCount(current?.ToolCount ?? 0);
            dot.Opacity = currentState.Alpha;
            dot.Bind(Border.BackgroundProperty, row.GetResourceObservable(currentState.Ink));
            AutomationProperties.SetName(dot, currentState.Title);
        };
        return row;
    }

    private async Task FinishMcpUpdateAsync(Task update)
    {
        try { await update; RefreshContextUsage(); }
        catch (Exception error) { Notice(error.Message); }
    }

    private async Task DeleteMcpAsync(Page page, McpServerConfiguration server)
    {
        if (page != _settingsPage) return;
        if (!await McpConfirmAsync(Get("Delete MCP Server?"), Get("Delete %1$s and remove its tools?").Replace("%1$s", server.Name),
            "Cancel", "Delete") || page != _settingsPage) return;
        try { await _runtime.RemoveMcpAsync(server.Id); }
        catch (Exception e) { Notice(e.Message); }
    }

    private async Task<bool> McpConfirmAsync(string title, string body, string cancelText, string confirmText)
    {
        var dialog = new WebPageDialog(title, ReducedMotion, scaleFromCenter: true);
        var message = new TextBlock { Text = body, FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        message.Bind(TextBlock.ForegroundProperty, message.GetResourceObservable("Muted"));
        var cancel = MaterialControls.DialogAction(cancelText, "CancelMcp" + confirmText);
        var confirm = MaterialControls.DialogAction(confirmText, "ConfirmMcp" + confirmText);
        confirm.Bind(Button.ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("yes");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(message); dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, cancel) == "yes";
    }
}
