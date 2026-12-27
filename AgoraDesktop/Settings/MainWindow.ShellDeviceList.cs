using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderDevices(StackPanel section)
    {
        var rows = new List<Control>();
        var page = _settingsPage;
        foreach (var device in _runtime.ConchConfigurations)
        {
            var current = device;
            rows.Add(DeviceRow("Conch", device.Name, device.Description, device.Enabled,
                activate => EditDevice(current, enableOnSave: activate),
                () => _runtime.ConchConfigurations.Contains(current), () => _runtime.RemoveConch(current.Id),
                on =>
                {
                    if (on && !_runtime.HasConchSession(current.Id)) return false;
                    var next = current with { Enabled = on };
                    _runtime.SaveConch(next);
                    current = next;
                    return true;
                }));
        }
        foreach (var device in _runtime.SshConfigurations)
        {
            var current = device;
            rows.Add(DeviceRow("SSH", device.Name, device.Description, device.Enabled,
                activate => EditDevice(null, current, activate),
                () => _runtime.SshConfigurations.Contains(current), () => _runtime.RemoveSsh(current.Id),
                on =>
                {
                    if (on && (!_runtime.HasSshSession(current.Id) || string.IsNullOrEmpty(current.HostKey))) return false;
                    var next = current with { Enabled = on };
                    _runtime.SaveSsh(next);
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

        bool Current() => _settingsPage == page && _settingsDestination == "shell" && _runtime.ShellEnabled;

        Control DeviceRow(string protocol, string name, string description, bool enabled,
            Action<bool> edit, Func<bool> exists, Action remove, Func<bool, bool> save)
        {
            var more = MaterialControls.IconButton("ShellDeviceOptions", UiText.Get("Options"),
                SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            void Menu()
            {
                if (!Current() || !exists()) return;
                OpenMessageMenu(more, [
                    new("EditShellDevice", UiText.Get("Edit"), RoundedIcons.Edit, () => { if (Current() && exists()) edit(false); }),
                    new("DeleteShellDevice", UiText.Get("Delete"), RoundedIcons.Delete, async () =>
                    {
                        if (!Current() || !exists()) return;
                        string message = UiText.Get("Are you sure you want to delete \"%1$s\"?").Replace("%1$s", name);
                        if (!await ConfirmDestructiveActionAsync("Delete Shell Device?", message, "Delete", "Cancel") ||
                            !Current() || !exists()) return;
                        try
                        {
                            remove();
                            section.Children.RemoveAt(section.Children.Count - 1);
                            RenderDevices(section);
                            RefreshContextUsage();
                        }
                        catch (Exception error) { Notice(error.Message); }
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
                        // Session credentials are deliberately memory-only. Verify in the editor before enabling.
                        edit(true);
                        return Task.FromResult(false);
                    }
                    RefreshContextUsage();
                    return Task.FromResult(true);
                }
                catch (Exception error) { Notice(UiText.Get(error.Message)); return Task.FromResult(false); }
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
