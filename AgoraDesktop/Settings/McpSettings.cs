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
using static AgoraDesktop.McpPresentation;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class McpSettings(McpServerCatalog settings, IMcpStatus registry, IToolSettingsHost surface)
{
    private McpEditor? editor;

    public bool GuardNavigation(Action leave)
    {
        if (editor?.GuardNavigation(leave) == true) return true;
        editor = null;
        return false;
    }

    private void EditMcp(Page page, McpServerEntry? server)
    {
        if (!surface.IsCurrent(page) || !settings.Enabled) return;
        try
        {
            editor = new McpEditor(settings, registry, surface);
            editor.Open(server);
        }
        catch (Exception error)
        {
            editor = null;
            surface.Notice(Get(error.Message));
        }
    }

    public void Open(Page page, bool entering)
    {
        editor = null;
        var refreshRows = new Dictionary<string, Func<McpServerEntry, McpServerSnapshot?, bool>>(StringComparer.Ordinal);
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (!surface.IsCurrent(page)) return;
            RenderServers();
            surface.ToolsChanged();
        });
        page.AttachedToVisualTree += (_, _) => registry.Changed += Changed;
        page.DetachedFromVisualTree += (_, _) => registry.Changed -= Changed;
        bool displayed = settings.Enabled;
        var enabled = Page.SwitchAsync("SettingsMcpEnabled", "Enable MCP Tools",
            "Allow the model to use tools from external MCP servers", ChatIcons.Mcp, () => displayed = settings.Enabled,
            async () =>
            {
                if (!surface.IsCurrent(page)) return;
                try
                {
                    var update = settings.ChangeEnabledAsync(displayed);
                    RenderServers();
                    surface.ToolsChanged();
                    await update;
                }
                catch (Exception e)
                {
                    if (!surface.IsCurrent(page)) return;
                    RenderServers();
                    surface.Notice(Get(e.Message));
                }
            });
        page.Body.Children.Add(Page.Group("MCP", enabled));
        void RenderServers()
        {
            var servers = settings.Read();
            var snapshots = registry.Snapshots.ToDictionary(s => s.Id, StringComparer.Ordinal);
            if (settings.Enabled && page.Body.Children.Count > 1 &&
                refreshRows.Keys.SequenceEqual(servers.Select(s => s.Id)))
            {
                // Leave toggles and an open options menu mounted during registry updates.
                if (servers.All(server => refreshRows[server.Id](server, snapshots.GetValueOrDefault(server.Id)))) return;
            }
            if (page.Body.Children.Count > 1) page.Body.Children.RemoveAt(1);
            refreshRows.Clear();
            if (!settings.Enabled) return;
            var rows = new List<Control>();
            foreach (var server in servers)
            {
                rows.Add(McpServerRow(page, server, snapshots.GetValueOrDefault(server.Id), out var refresh));
                refreshRows.Add(server.Id, refresh);
            }
            if (rows.Count == 0)
                rows.Add(McpEmpty("SettingsNoMcp", "No MCP servers",
                    "Add a Streamable HTTP or SSE endpoint to make its tools available in conversations.", ChatIcons.Mcp));
            rows.Add(Page.Add("SettingsAddMcp", "Add MCP Server", () => EditMcp(page, null)));
            page.Body.Children.Add(Page.Group("MCP Servers", rows.ToArray()));
        }

        RenderServers();
        if (entering && settings.Enabled) _ = RefreshMcpPageAsync(settings, surface);
    }

    private Control McpServerRow(Page page, McpServerEntry server, McpServerSnapshot? snapshot,
        out Func<McpServerEntry, McpServerSnapshot?, bool> refresh)
    {
        var state = McpStatus(server.Enabled ? snapshot?.Status : null);
        string name = server.Name;
        var toggle = MaterialControls.Switch("SettingsServerEnabled", name, server.Enabled, next =>
        {
            if (!surface.IsCurrent(page) || !settings.Enabled) return Task.FromResult(false);
            if (next && server.MissingCredentials)
            {
                surface.Notice(Get(server.Transport == McpTransport.Stdio ? "Session environment required" : "Session headers required"));
                EditMcp(page, server);
                return Task.FromResult(false);
            }
            try
            {
                var change = settings.SetEnabled(server, next);
                server = change.Entry;
                _ = FinishMcpUpdateAsync(change.Completion);
                return Task.FromResult(true);
            }
            catch (Exception failure) { surface.Notice(Get(failure.Message)); return Task.FromResult(false); }
        }, true);
        var more = MaterialControls.IconButton("McpOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
        more.Click += (_, e) =>
        {
            e.Handled = true;
            if (!surface.IsCurrent(page) || !settings.Enabled) return;
            var opened = server;
            surface.ShowMenu(more, [
                new MaterialMenuItem("McpRefresh", Get("Reconnect"), RoundedIcons.Refresh, () => { if (surface.IsCurrent(page)) _ = RefreshMcpPageAsync(settings, surface, opened); }),
                new MaterialMenuItem("McpDelete", Get("Delete"), RoundedIcons.Delete,
                    () => _ = DeleteMcpAsync(page, opened), Destructive: true)
            ]);
        };
        var actions = new StackPanel { Spacing = 2, Orientation = Orientation.Horizontal, Children = { toggle, more } };
        var row = Page.Row("SettingsMcpServer", name, McpEnabledCount(snapshot?.ToolCount ?? 0),
            ChatIcons.Mcp, () => EditMcp(page, server), actions);
        row.Padding = new Thickness(16, 16, 6, 16);
        var content = (Grid)row.Content!;
        content.Children.OfType<MaterialIcon>().First().Bind(MaterialIcon.ForegroundProperty, row.GetResourceObservable("Muted"));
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
            if (server != updated) return false;
            var currentState = McpStatus(server.Enabled ? current?.Status : null);
            title.Text = server.Name;
            ((TextBlock)labels.Children[1]).Text = McpEnabledCount(current?.ToolCount ?? 0);
            dot.Opacity = currentState.Alpha;
            dot.Bind(Border.BackgroundProperty, row.GetResourceObservable(currentState.Ink));
            AutomationProperties.SetName(dot, currentState.Title);
            return true;
        };
        return row;
    }

    private async Task FinishMcpUpdateAsync(Task update)
    {
        try { await update; if (!surface.Closing) surface.ToolsChanged(); }
        catch (Exception error) { if (!surface.Closing) surface.Notice(Get(error.Message)); }
    }

    private async Task DeleteMcpAsync(Page page, McpServerEntry server)
    {
        if (!surface.IsCurrent(page) || !settings.Current(server)) return;
        try
        {
            var deletion = settings.PrepareDeletion(server);
            var question = SettingsConfirmation.Compact(surface.ReducedMotion, Get("Delete MCP Server?"),
                    Get("Delete %1$s and remove its tools?").Replace("%1$s", server.Name), "Cancel", "Delete");
            await surface.Writes.DeleteAsync(surface, page, question, deletion.TryCommitAsync);
        }
        catch (Exception e) { if (surface.IsCurrent(page)) surface.Notice(e.Message); }
    }
}
