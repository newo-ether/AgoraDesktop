using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class ShellSettings(IShellSettings devices, IToolSettingsHost surface)
{
    private ShellDeviceEditor? editor;

    public void Close()
    {
        editor?.Close();
        editor = null;
    }

    public bool GuardNavigation(Action leave)
    {
        if (editor?.GuardNavigation(leave) == true) return true;
        Close();
        return false;
    }

    private void EditDevice(ConchServerConfiguration? conch, SshServerConfiguration? ssh = null, bool enableOnSave = false)
    {
        Close();
        editor = new ShellDeviceEditor(devices, surface);
        editor.Open(conch, ssh, enableOnSave);
    }

    public void Open(Page page)
    {
        Close();
        DesktopSettingsReveal? details = null;
        DesktopSettingsReveal? approval = null;
        Button? main = null;
        void Show(bool enabled)
        {
            main!.CornerRadius = enabled ? new CornerRadius(24, 24, 5, 5) : new CornerRadius(24);
            approval!.SetExpanded(enabled);
            details!.SetExpanded(enabled);
        }
        Button Row(ShellPreference preference, string key, string label, string description, Func<bool> read, string icon)
        {
            var row = DesktopSettingsPage.Switch("Setting" + key, label, description, icon, read, () =>
            {
                if (!surface.IsCurrent(page)) return;
                try
                {
                    bool next = !read();
                    devices.SetPreference(preference, next);
                    if (key == "shellEnabled") Show(next);
                    surface.ToolsChanged();
                }
                catch (Exception error) { surface.Notice(error.Message); }
            });
            row.MinHeight = 80;
            row.VerticalContentAlignment = VerticalAlignment.Center;
            return row;
        }
        page.Body.Children.Clear();
        main = Row(ShellPreference.Tools, "shellEnabled", "Enable Shell Tools", "Allow the model to execute shell commands via remote servers", () => devices.ShellEnabled, RoundedIcons.Terminal);
        var confirm = Row(ShellPreference.Confirmation, "shellConfirmEnabled", "Confirm Shell Actions",
            "Ask before the assistant runs commands or writes files, including on this computer", () => devices.ShellConfirmEnabled, ShellDeviceIcons.Shield);
        confirm.CornerRadius = new CornerRadius(5, 5, 24, 24);
        approval = new DesktopSettingsReveal(confirm, devices.ShellEnabled, surface.ReducedMotion);
        page.Body.Children.Add(DesktopSettingsPage.Group("Shell", main, approval));
        var local = Row(ShellPreference.Local, "localShellEnabled", "Enable Local Shell", ExecutionPlatform.Current.LocalShellHint,
            () => devices.LocalShellEnabled, RoundedIcons.Terminal);
        var section = new StackPanel { Spacing = page.Body.Spacing };
        section.Children.Add(DesktopSettingsPage.Group("Local Shell", local));
        RenderDevices(page, section);
        details = new DesktopSettingsReveal(section, devices.ShellEnabled, surface.ReducedMotion);
        page.Body.Children.Add(details);
        Show(devices.ShellEnabled);
    }

    private void RenderDevices(Page page, StackPanel section)
    {
        var rows = new List<Control>();
        foreach (var device in devices.ConchConfigurations)
        {
            var current = device;
            rows.Add(DeviceRow("Conch", device.Name, device.Description, device.Enabled && devices.HasConchSession(device.Id),
                activate => EditDevice(current, enableOnSave: activate),
                () => devices.ConchConfigurations.Contains(current), () => devices.PrepareDeletion(current),
                on =>
                {
                    if (on && !devices.HasConchSession(current.Id)) return false;
                    var next = current with { Enabled = on };
                    devices.SaveConch(next);
                    current = next;
                    return true;
                }));
        }
        foreach (var device in devices.SshConfigurations)
        {
            var current = device;
            rows.Add(DeviceRow("SSH", device.Name, device.Description, device.Enabled && devices.HasSshSession(device.Id) && !string.IsNullOrEmpty(device.HostKey),
                activate => EditDevice(null, current, activate),
                () => devices.SshConfigurations.Contains(current), () => devices.PrepareDeletion(current),
                on =>
                {
                    if (on && (!devices.HasSshSession(current.Id) || string.IsNullOrEmpty(current.HostKey))) return false;
                    var next = current with { Enabled = on };
                    devices.SaveSsh(next);
                    current = next;
                    return true;
                }));
        }
        if (rows.Count == 0)
        {
            var empty = Page.Empty("SettingsNoDevices", UiText.Get("No devices configured"), "", ShellDeviceIcons.Devices, compactLabels: false);
            var icon = ((Grid)empty.Content!).Children[0];
            icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Muted"));
            rows.Add(empty);
        }
        rows.Add(Page.Add("SettingsAddDevice", "Add Device", () => { if (Current()) EditDevice(null); }));
        section.Children.Add(Page.Group("Devices", rows.ToArray()));

        bool Current() => surface.IsCurrent(page) && devices.ShellEnabled;

        Control DeviceRow(string protocol, string name, string description, bool enabled,
            Action<bool> edit, Func<bool> exists, Func<SettingsDeletion> prepare, Func<bool, bool> save)
        {
            var more = MaterialControls.IconButton("ShellDeviceOptions", UiText.Get("Options"),
                SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            void Menu()
            {
                if (!Current() || !exists()) return;
                surface.ShowMenu(more, [
                    new("EditShellDevice", UiText.Get("Edit"), RoundedIcons.Edit, () => { if (Current() && exists()) edit(false); }),
                    new("DeleteShellDevice", UiText.Get("Delete"), RoundedIcons.Delete, async () =>
                    {
                        if (!Current() || !exists()) return;
                        string message = UiText.Get("Are you sure you want to delete \"%1$s\"?").Replace("%1$s", name);
                        try
                        {
                            var deletion = prepare();
                            var question = SettingsConfirmation.Destructive(surface.ReducedMotion, "Delete Shell Device?", message, "Delete");
                            if (!await surface.Writes.DeleteAsync(surface, page, question, deletion.TryCommitAsync) || !Current()) return;
                            section.Children.RemoveAt(section.Children.Count - 1);
                            RenderDevices(page, section);
                            surface.ToolsChanged();
                        }
                        catch (Exception error) { if (Current()) surface.Notice(error.Message); }
                    }, Destructive: true)
                ]);
            }
            more.Click += (_, _) => Menu();
            var toggle = MaterialControls.Switch("DeviceEnabled", name, enabled, on =>
            {
                if (!Current() || !exists()) return Task.FromResult(false);
                try
                {
                    if (!save(on))
                    {
                        // An older or locked record may have no usable credential.
                        edit(true);
                        return Task.FromResult(false);
                    }
                    surface.ToolsChanged();
                    return Task.FromResult(true);
                }
                catch (Exception error) { surface.Notice(UiText.Get(error.Message)); return Task.FromResult(false); }
            }, fullSize: true);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { toggle, more } };
            var row = Page.Row(protocol == "SSH" ? "SettingsSshDevice" : "SettingsDevice", name,
                description, ShellDeviceIcons.Devices, () => { if (Current() && exists()) edit(false); }, actions);
            row.Padding = new Thickness(16, row.Padding.Top, 6, row.Padding.Bottom);
            var labels = (StackPanel)((Grid)row.Content!).Children[1];
            var title = (TextBlock)labels.Children[0];
            var summary = (TextBlock)labels.Children[1];
            summary.MaxLines = 2;
            summary.TextTrimming = TextTrimming.CharacterEllipsis;
            title.MaxLines = 1;
            title.TextWrapping = TextWrapping.NoWrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            var text = new TextBlock { Text = protocol, FontSize = 11, LineHeight = 16, FontWeight = FontWeight.Medium };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnPrimaryContainer"));
            var badge = new Border { Name = "DeviceProtocolBadge", Child = text, CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("PrimaryContainer"));
            var heading = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
            DockPanel.SetDock(badge, Dock.Right);
            heading.Children.Add(badge);
            labels.Children[0] = heading;
            heading.Children.Add(title);
            return row;
        }
    }
}
