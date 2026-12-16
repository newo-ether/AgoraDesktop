using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderDevices(Page page)
    {
        var rows = new List<Control>();
        foreach (var device in _runtime.ConchConfigurations)
        {
            bool session = _runtime.HasConchSession(device.Id);
            string state = !device.Enabled ? "Off" : session ? "Enabled" : "API key required";
            rows.Add(Page.Row("SettingsDevice", device.Name, $"Conch · {state} · {device.Endpoint.Authority}",
                RoundedIcons.Terminal, () => EditDevice(device)));
        }
        if (rows.Count == 0)
            rows.Add(Page.Empty("SettingsNoDevices", "No devices configured", "", RoundedIcons.Terminal));
        rows.Add(Page.Add("SettingsAddDevice", "Add Device", () => EditDevice(null)));
        page.Body.Children.Add(Page.Group("Devices", rows.ToArray()));
    }

    private void EditDevice(ConchServerConfiguration? original)
    {
        var name = ManagementInput("DeviceName", original?.Name);
        var url = ManagementInput("DeviceUrl", original?.Endpoint.ToString());
        var key = ManagementInput("DeviceKey", secret: true);
        bool enabled = original?.Enabled == true;
        key.PlaceholderText = original is not null && _runtime.HasConchSession(original.Id)
            ? "Leave blank to keep the current session key" : "Current session only";
        EditManagement("shell", original is null ? "Add Device" : "Edit Device", page =>
        {
            page.Body.Children.Add(Page.Group("Device",
                Field("Name", RoundedIcons.Label, name),
                Page.Switch("DeviceEnabled", "Enabled", "Allow Shell to use this device", RoundedIcons.Terminal,
                    () => enabled, () => enabled = !enabled)));
            page.Body.Children.Add(Page.Group("Conch", Field("Server URL", RoundedIcons.Link, url), Field("API Key", RoundedIcons.Key, key)));
        }, () =>
        {
            _runtime.SaveConch(new(original?.Id ?? Guid.NewGuid().ToString("N"), (name.Text ?? "").Trim(),
                new Uri((url.Text ?? "").Trim(), UriKind.Absolute), enabled), key.Text);
            return Task.CompletedTask;
        }, original is null ? null : () => { _runtime.RemoveConch(original.Id); return Task.CompletedTask; });
    }

    private void OpenMcpSettings(Page page, bool entering)
    {
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(page, _settingsPage)) return;
            RenderMcpSettings(page);
            RefreshContextUsage();
        });
        page.AttachedToVisualTree += (_, _) => _runtime.Mcp.Changed += Changed;
        page.DetachedFromVisualTree += (_, _) => _runtime.Mcp.Changed -= Changed;
        RenderMcpSettings(page);
        if (_runtime.McpToolsEnabled && entering) _ = ApplyMcpAsync(page, null);
    }


    private async Task ApplyMcpAsync(Page page, bool? enabled)
    {
        try
        {
            var change = enabled is null ? _runtime.RefreshMcpAsync() : _runtime.SetMcpToolsEnabledAsync(enabled.Value);
            if (ReferenceEquals(page, _settingsPage)) RenderMcpSettings(page);
            await change;
            RefreshContextUsage();
        }
        catch (Exception failure) { if (ReferenceEquals(page, _settingsPage)) Notice(failure.GetType().Name); }
    }

    private void RenderMcpSettings(Page page)
    {
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("MCP", Page.SwitchAsync("SettingsMcpEnabled", "Enable MCP Tools",
            "Allow the model to use tools from external MCP servers", WebChatIcons.Mcp, () => _runtime.McpToolsEnabled,
            () => ApplyMcpAsync(page, !_runtime.McpToolsEnabled))));
        if (!_runtime.McpToolsEnabled) return;
        var rows = new List<Control>();
        var snapshots = _runtime.Mcp.Snapshots;
        foreach (var server in _runtime.McpConfigurations)
        {
            var status = snapshots.FirstOrDefault(s => s.Id == server.Id);
            string label = !server.Enabled ? "Off" :
                server.RequiresHeaders && server.Headers.Count == 0 ? "Session headers required" :
                server.RequiresEnvironment && server.Environment.Count == 0 ? "Session environment required" :
                status?.Status switch
                {
                    "connecting" => "Connecting…",
                    "connected" => $"Connected · {status.ToolCount} tools",
                    "error" => "Connection error · " + status.Error,
                    _ => "Idle"
                };
            var toggle = SwitchControl("SettingsServerEnabled", server.Name, server.Enabled,
                next => _runtime.SaveMcpAsync(server.WithEnabled(next)), true);
            rows.Add(Page.Row("SettingsMcpServer", server.Name, label, WebChatIcons.Mcp, () => EditMcp(server), toggle));
        }
        if (rows.Count == 0)
            rows.Add(Page.Empty("SettingsNoMcp", "No MCP servers",
                "Add a Streamable HTTP, SSE or stdio server to make its tools available in conversations.", WebChatIcons.Mcp));
        rows.Add(Page.Add("SettingsAddMcp", "Add MCP Server", () => EditMcp(null)));
        page.Body.Children.Add(Page.Group("MCP Servers", rows.ToArray()));
    }

    private void EditMcp(McpServerConfiguration? original)
    {
        string id = original?.Id ?? Guid.NewGuid().ToString("N");
        var transport = original?.Transport ?? McpTransport.StreamableHttp;
        bool enabled = original?.Enabled == true;
        var disabled = new HashSet<string>(original?.DisabledTools ?? new HashSet<string>(), StringComparer.Ordinal);
        var name = ManagementInput("McpName", original?.Name);
        var url = ManagementInput("McpUrl", original?.Endpoint?.ToString());
        var command = ManagementInput("McpCommand", original?.Command);
        var args = ManagementInput("McpArguments", JsonSerializer.Serialize(original?.Arguments ?? []), true);
        var directory = ManagementInput("McpDirectory", original?.WorkingDirectory);
        var values = new List<(TextBox Key, TextBox Value)>();
        var credentials = new ContentControl();
        var network = Page.Group("Connection", Field("Server URL", RoundedIcons.Link, url));
        var process = Page.Group("Process", Field("Executable path", RoundedIcons.Terminal, command),
            Field("Arguments (JSON array)", RoundedIcons.DataObject, args), Field("Working directory", RoundedIcons.Folder, directory));
        void RefreshFields()
        {
            bool local = transport == McpTransport.Stdio;
            network.IsVisible = !local;
            process.IsVisible = local;
            var rows = new List<Control>();
            foreach (var item in values)
            {
                if (item.Key.Parent is Panel previous) previous.Children.Clear();
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 8 };
                var remove = SettingsControls.Action(RoundedIcons.Delete, "Remove");
                remove.Click += (_, _) => { values.Remove(item); RefreshFields(); };
                Grid.SetColumn(item.Value, 1); Grid.SetColumn(remove, 2);
                line.Children.Add(item.Key); line.Children.Add(item.Value); line.Children.Add(remove);
                var field = new Border { Child = line, Padding = new Thickness(16, 8) };
                field.Bind(Border.BackgroundProperty, field.GetResourceObservable("Tonal1"));
                rows.Add(field);
            }
            rows.Add(Page.Add("McpAddSecret", local ? "Add Variable" : "Add Header", () =>
            {
                var key = ManagementInput("McpSecretName"); key.PlaceholderText = "Name";
                var value = ManagementInput("McpSecretValue", secret: true); value.PlaceholderText = "Value";
                values.Add((key, value)); RefreshFields(); key.Focus();
            }));
            credentials.Content = Page.Group((local ? "Environment" : "Custom Headers") + " · Current session only", rows.ToArray());
        }
        EditManagement("mcp", original is null ? "Add MCP Server" : "Edit MCP Server", page =>
        {
            DesktopPillTabs? tabs = null;
            tabs = new DesktopPillTabs(["HTTP", "SSE", "Stdio"], "McpTransport", ReducedMotion, index =>
            {
                if (index == (int)transport) return;
                if (index == 2 || transport == McpTransport.Stdio) values.Clear();
                transport = (McpTransport)index;
                tabs!.Select(index);
                RefreshFields();
            });
            tabs.Select((int)transport, false);
            page.Body.Children.Add(Page.Group("General", Field("Name", RoundedIcons.Label, name),
                Page.Switch("McpEnabled", "Enabled", "Connect when MCP tools are enabled", WebChatIcons.Mcp,
                    () => enabled, () => enabled = !enabled),
                Page.IconFieldRow("McpProtocol", RoundedIcons.DataObject, "Transport", tabs)));
            page.Body.Children.Add(network);
            page.Body.Children.Add(process);
            page.Body.Children.Add(credentials);
            RefreshFields();
            if (original is { RequiresEnvironment: true } or { RequiresHeaders: true })
                page.Body.Children.Add(new TextBlock { Text = "Leave the list empty to retain session values for the same connection.",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            var tools = _runtime.Mcp.RemoteTools(id).Select(tool => (Control)Page.Switch("McpTool", tool.Name, tool.Description,
                RoundedIcons.Extension, () => !disabled.Contains(tool.Name), () =>
                { if (!disabled.Add(tool.Name)) disabled.Remove(tool.Name); })).ToArray();
            if (tools.Length > 0) page.Body.Children.Add(Page.Group("Tools", tools));
        }, () =>
        {
            bool local = transport == McpTransport.Stdio;
            Uri? endpoint = local ? null : new Uri((url.Text ?? "").Trim(), UriKind.Absolute);
            var arguments = local ? JsonSerializer.Deserialize<string[]>(args.Text ?? "[]")
                ?? throw new ArgumentException("Enter a JSON array of strings.") : [];
            var working = local && !string.IsNullOrWhiteSpace(directory.Text) ? directory.Text.Trim() : null;
            var entries = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in values)
            {
                string key = item.Key.Text?.Trim() ?? "";
                if (key.Length == 0 || !entries.TryAdd(key, item.Value.Text ?? "")) throw new ArgumentException("Enter a unique name.");
            }
            bool same = original?.Transport == transport && (local
                ? original.Command == command.Text?.Trim() && original.Arguments.SequenceEqual(arguments) && original.WorkingDirectory == working
                : original.Endpoint == endpoint);
            bool retain = same && entries.Count == 0;
            return _runtime.SaveMcpAsync(new(id, (name.Text ?? "").Trim(), endpoint, transport, enabled,
                headers: local ? null : retain ? original!.Headers : entries, disabledTools: disabled,
                requiresHeaders: !local && entries.Count == 0 && original?.RequiresHeaders == true,
                command: local ? command.Text?.Trim() : null, arguments: arguments, workingDirectory: working,
                environment: !local ? null : retain ? original!.Environment : entries,
                requiresEnvironment: local && entries.Count == 0 && original?.RequiresEnvironment == true));
        }, original is null ? null : () => _runtime.RemoveMcpAsync(id));
    }
}
