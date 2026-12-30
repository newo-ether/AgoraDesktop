using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.McpPresentation;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class McpEditor(McpServerCatalog settings, IMcpStatus registry, IToolSettingsHost surface)
{
    private Func<bool>? _mcpDirty;
    private Page? active;

    public bool GuardNavigation(Action leave)
    {
        if (active is not { } page || !surface.IsCurrent(page) || _mcpDirty == null || !_mcpDirty()) return false;
        if (!surface.DialogOpen) _ = ConfirmLeaveAsync(page, leave);
        return true;
    }

    private async Task ConfirmLeaveAsync(Page page, Action leave)
    {
        if (await SettingsConfirmation.Compact(surface.ReducedMotion, Get("Unsaved changes"), Get("You have unsaved changes. Discard them?"), "Keep editing", "Discard").ShowAsync(surface.ShowAsync)
            && surface.IsCurrent(page))
        {
            _mcpDirty = null;
            leave();
        }
    }

    public void Open(McpServerEntry? entry)
    {
        var original = entry != null ? settings.BeginEdit(entry) : null;
        var page = new Page(Get(original is null ? "Add MCP Server" : "Edit MCP Server"), () => surface.ReturnToCategory("mcp"), () => surface.ReducedMotion);
        string id = original?.Id ?? Guid.NewGuid().ToString("N");
        var transport = original?.Transport ?? McpTransport.StreamableHttp;
        var disabled = new HashSet<string>(original?.DisabledTools ?? new HashSet<string>(), StringComparer.Ordinal);
        var name = Fields.Input("McpName", original?.Name);
        var url = Fields.Input("McpUrl", original?.Endpoint?.AbsoluteUri);
        var command = Fields.Input("McpCommand", original?.Command);
        var args = Fields.Input("McpArguments", JsonSerializer.Serialize(original?.Arguments ?? []));
        var directory = Fields.Input("McpDirectory", original?.WorkingDirectory);
        var headers = new McpSessionFields(false, original?.Headers, surface.ReducedMotion);
        var environment = new McpSessionFields(true, original?.Environment, surface.ReducedMotion);
        var enteredHeaders = new McpSessionFields(false, null, surface.ReducedMotion);
        var enteredEnvironment = new McpSessionFields(true, null, surface.ReducedMotion);

        var save = SettingsControls.Action(RoundedIcons.Save, Get("Save"));
        save.Name = "SettingsEditorSave";
        page.HeaderActions.Children.Add(save);
        var error = new TextBlock { Name = "SettingsEditorError", IsVisible = false, TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        page.Body.Children.Add(error);
        var validation = new TextBlock
        {
            Name = "McpUrlError", Text = Get("Enter a valid http:// or https:// URL"),
            FontSize = 11, LineHeight = 16, LetterSpacing = .4, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 4, 16, 0)
        };
        validation.Bind(TextBlock.ForegroundProperty, validation.GetResourceObservable("Error"));
        var address = Fields.Outlined(url);
        Avalonia.Automation.AutomationProperties.SetName(url, Get("Server URL"));
        var connection = Page.Group("Connection");
        page.Body.Children.Add(connection);
        var secrets = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        page.Body.Children.Add(secrets);
        bool Local() => transport == McpTransport.Stdio;
        string TextOf(TextBox box) => box.Text?.Trim() ?? "";
        Uri? Endpoint() => Uri.TryCreate(TextOf(url), UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme is "http" or "https" && endpoint.Host.Length > 0 && endpoint.UserInfo.Length == 0 &&
            endpoint.Fragment.Length == 0 && endpoint.IsWellFormedOriginalString() ? endpoint : null;
        bool SameCommand() => original?.Transport == McpTransport.Stdio && TextOf(command) == original.Command &&
            TextOf(args) == JsonSerializer.Serialize(original.Arguments) && TextOf(directory) == (original.WorkingDirectory ?? "");
        // An entered URL or executable never inherits another connection's session credentials.
        McpSessionFields CurrentSecrets() => Local()
            ? original?.Environment.Count > 0 && !SameCommand() ? enteredEnvironment : environment
            : original?.Headers.Count > 0 && original.Endpoint != Endpoint() ? enteredHeaders : headers;
        void Validate()
        {
            bool invalid = !Local() && !string.IsNullOrWhiteSpace(url.Text) && Endpoint() is null;
            validation.IsVisible = invalid;
            address.SetError(invalid);
            save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text) &&
                (Local() ? Path.IsPathFullyQualified(TextOf(command)) : Endpoint() is not null);
            secrets.Content = CurrentSecrets().Group;
        }
        foreach (var box in new[] { name, url, command, args, directory }) box.TextChanging += (_, _) => Validate();

        Action? redrawConnection = null;
        DesktopPillTabs? tabs = null;
        tabs = new DesktopPillTabs([Get("Streamable HTTP"), Get("SSE"), "Stdio"], "McpTransport", surface.ReducedMotion, index =>
        {
            var next = (McpTransport)index;
            if (next == transport) return;
            bool change = Local() != (next == McpTransport.Stdio);
            transport = next;
            tabs!.Select(index);
            if (change) redrawConnection?.Invoke();
            Validate();
        });
        // Retain the full protocol name in the compact pane whenever its measured text fits.
        if (tabs.Children[0] is Button { Content: TextBlock caption } http)
        {
            string full = Get("Streamable HTTP");
            Avalonia.Automation.AutomationProperties.SetName(http, full);
            var sample = new TextBlock { Text = full, FontSize = 13, FontWeight = FontWeight.SemiBold };
            http.SizeChanged += (_, _) =>
            {
                bool compact = http.Bounds.Width < 144;
                caption.FontSize = compact ? 13 : 14;
                http.Padding = new Thickness(compact ? 4 : 12, 0);
                sample.FontFamily = caption.FontFamily;
                sample.Measure(Size.Infinity);
                caption.Text = http.Bounds.Width < sample.DesiredSize.Width + 8 ? "HTTP" : full;
            };
        }
        tabs.Select((int)transport, false);
        var protocols = Fields.Row("McpProtocol", McpSettingsIcons.SwapHoriz, "Transport", tabs, 10);
        var title = Fields.Row("McpNameField", RoundedIcons.Label, "Name", Fields.Outlined(name));
        var network = Fields.Row("McpUrlField", RoundedIcons.Link, "Server URL", new StackPanel { Children = { address, validation } });
        var executable = Fields.Row("McpCommandField", RoundedIcons.Terminal, "Executable path", Fields.Outlined(command));
        var arguments = Fields.Row("McpArgumentsField", RoundedIcons.DataObject, "Arguments (JSON array)", Fields.Outlined(args));
        var folder = Fields.Row("McpDirectoryField", RoundedIcons.Folder, "Working directory", Fields.Outlined(directory));
        // Detaching the protocol tabs stops their spring and snaps to the target.
        // Only the transport-specific rows change. Keep both drafts alive.
        var common = Page.Group(null, protocols, title, network);
        common.Children.Remove(network);
        while (common.Children.Count > 0)
        {
            var row = common.Children[0];
            common.Children.RemoveAt(0);
            connection.Children.Add(row);
        }
        var localRows = Page.Group(null, executable, arguments, folder);
        ((Border)executable).CornerRadius = Page.GroupCorners(2, 5);
        executable.Margin = new Thickness(0, 2, 0, 0);
        var remoteFields = new DesktopSettingsReveal(network, !Local(), surface.ReducedMotion);
        var localFields = new DesktopSettingsReveal(localRows, Local(), surface.ReducedMotion);
        connection.Children.Add(remoteFields);
        connection.Children.Add(localFields);
        void DrawConnection()
        {
            localFields.IsEnabled = Local();
            remoteFields.IsEnabled = !Local();
            localFields.SetExpanded(Local());
            remoteFields.SetExpanded(!Local());
        }
        redrawConnection = DrawConnection;
        DrawConnection();
        Validate();
        if (original is not null) AttachMcpStatus(page, entry!, original, disabled);
        var inputs = new[] { name, url, command, args, directory };
        string?[] initial = inputs.Select(box => box.Text).ToArray();
        _mcpDirty = () => transport != (original?.Transport ?? McpTransport.StreamableHttp)
            || !inputs.Select(box => box.Text).SequenceEqual(initial)
            || !disabled.SetEquals(original?.DisabledTools ?? new HashSet<string>())
            || headers.Dirty || environment.Dirty || enteredHeaders.Dirty || enteredEnvironment.Dirty;
        save.Click += async (_, _) =>
        {
            if (!surface.IsCurrent(page) || _mcpDirty == null || !save.IsEnabled) return;
            try
            {
                bool local = Local();
                var entries = CurrentSecrets().Read();
                string[] values = local ? JsonSerializer.Deserialize<string[]>(TextOf(args).Length == 0 ? "[]" : TextOf(args))
                    ?? throw new JsonException() : [];
                // Newly entered executables require a deliberate enable from the server list.
                bool enabled = local ? SameCommand() && original!.Enabled : original?.Enabled ?? true;
                var server = new McpServerConfiguration(id, TextOf(name), local ? null : Endpoint(), transport, enabled,
                    headers: local ? null : entries, disabledTools: disabled,
                    requiresHeaders: !local && entries.Count == 0 && original is { RequiresHeaders: true, Headers.Count: 0 },
                    command: local ? TextOf(command) : null, arguments: values,
                    workingDirectory: local && TextOf(directory).Length > 0 ? TextOf(directory) : null,
                    environment: local ? entries : null,
                    requiresEnvironment: local && entries.Count == 0 && original is { RequiresEnvironment: true, Environment.Count: 0 });
                // Configuration persistence is synchronous; discovery belongs to the registry.
                var connecting = settings.SaveAsync(entry, server);
                _mcpDirty = null;
                surface.ReturnToCategory("mcp");
                await connecting;
                if (!surface.Closing) surface.ToolsChanged();
            }
            catch (Exception e)
            {
                string message = e is JsonException ? Get("Enter a JSON array of strings.") :
                    e is FormatException ? Get("Use a unique, non-reserved HTTP header name") : Get(e.Message);
                if (!surface.IsCurrent(page)) { if (!surface.Closing) surface.Notice(message); return; }
                error.Text = message; error.IsVisible = true; page.Viewport.Offset = default;
            }
        };
        active = page;
        surface.ShowEditor(page, "mcp");
    }

    private void AttachMcpStatus(Page page, McpServerEntry entry, McpServerConfiguration server, HashSet<string> disabled)
    {
        var host = new Grid();
        var row = new Border { Padding = new Thickness(16, 12), Child = new CrossfadeSurface(host) };
        row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        page.Body.Children.Add(Page.Group("Status", row));
        Control? tools = null;
        FrameTimer? fade = null;
        McpServerSnapshot? previous = null;
        IReadOnlyList<McpRemoteTool>? previousTools = null;
        void Draw()
        {
            if (!settings.Current(entry)) return;
            var snapshot = registry.Snapshots.FirstOrDefault(s => s.Id == server.Id);
            var remote = registry.RemoteTools(server.Id);
            if (host.Children.Count != 0 && snapshot == previous && ReferenceEquals(remote, previousTools)) return;
            previous = snapshot;
            previousTools = remote;
            var state = McpStatus(snapshot?.Status);
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var title = new TextBlock { Text = state.Title, FontSize = 16, LineHeight = 23, LetterSpacing = .5, FontWeight = FontWeight.Medium };
            title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable(snapshot?.Status == "connecting" ? "Muted" : state.Ink));
            labels.Children.Add(title);
            string? detail = snapshot?.Status == "connected" ? McpEnabledCount(snapshot.ToolCount)
                : server.RequiresHeaders && server.Headers.Count == 0 ? Get("Session headers required")
                : server.RequiresEnvironment && server.Environment.Count == 0 ? Get("Session environment required") : snapshot?.Error;
            if (!string.IsNullOrEmpty(detail))
            {
                bool ok = snapshot?.Status == "connected";
                var line = new TextBlock { Text = detail, FontSize = ok ? 13 : 11, LineHeight = ok ? 19 : 16, LetterSpacing = ok ? .25 : .4, TextWrapping = TextWrapping.Wrap };
                line.Bind(TextBlock.ForegroundProperty, line.GetResourceObservable(ok ? "Muted" : "Error"));
                labels.Children.Add(line);
            }
            Control icon;
            if (snapshot?.Status == "connecting")
            {
                icon = new MaterialCircularProgress(22, 2, surface.ReducedMotion);
                icon.Bind(MaterialCircularProgress.ForegroundProperty, icon.GetResourceObservable("Primary"));
            }
            else
            {
                icon = SettingsControls.Glyph(snapshot?.Status switch
                {
                    "connected" => McpSettingsIcons.CheckCircle, "error" => McpSettingsIcons.Error, _ => McpSettingsIcons.CloudOff
                });
                icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(state.Ink));
            }
            icon.VerticalAlignment = VerticalAlignment.Center;
            var refresh = MaterialControls.IconButton("McpRefresh", Get("Reconnect"), SettingsControls.Glyph(RoundedIcons.Refresh), 48);
            refresh.Click += (_, _) => { if (surface.IsCurrent(page)) _ = RefreshMcpPageAsync(settings, surface, entry); };
            Grid.SetColumn(labels, 1); Grid.SetColumn(refresh, 2);
            var status = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,48"), ColumnSpacing = 16, Children = { icon, labels, refresh } };
            fade?.Stop();
            if (host.Children.Count == 0 || surface.ReducedMotion) { host.Children.Clear(); host.Children.Add(status); }
            else
            {
                var old = host.Children[^1];
                while (host.Children.Count > 1) host.Children.RemoveAt(0);
                old.IsHitTestVisible = false;
                status.Opacity = 0; host.Children.Add(status);
                long start = Stopwatch.GetTimestamp();
                fade = new FrameTimer(host, () =>
                {
                    double t = Math.Min(1, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 250);
                    status.Opacity = MotionClock.Standard.Ease(t); old.Opacity = 1 - status.Opacity;
                    if (t == 1) { fade!.Stop(); host.Children.Remove(old); }
                });
                fade.Start();
            }
            if (tools is not null) page.Body.Children.Remove(tools);
            var rows = remote.OrderBy(tool => tool.Name, StringComparer.Ordinal).Select(tool =>
                (Control)Page.Switch("McpTool", tool.Name, "", ChatIcons.Build, () => !disabled.Contains(tool.Name), () =>
                { if (!disabled.Add(tool.Name)) disabled.Remove(tool.Name); })).ToArray();
            if (rows.Length > 0)
            {
                tools = Page.Group(Get("Tools (%1$d)").Replace("%1$d", rows.Length.ToString()), rows);
                page.Body.Children.Add(tools);
            }
        }
        void Changed() => Dispatcher.UIThread.Post(() => { if (surface.IsCurrent(page)) Draw(); });
        page.AttachedToVisualTree += (_, _) => { registry.Changed += Changed; Draw(); };
        page.DetachedFromVisualTree += (_, _) => { fade?.Stop(); registry.Changed -= Changed; };
        Draw();
    }
}
