using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal sealed class ShellSettings(ShellDeviceCatalog devices, IToolSettingsHost surface)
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

    private void EditDevice(ShellDeviceEntry? device, bool enableOnSave = false)
    {
        Close();
        try
        {
            var edit = devices.BeginEdit(device);
            editor = new ShellDeviceEditor(edit, surface);
            editor.Open(enableOnSave);
        }
        catch (Exception failure)
        {
            Close();
            surface.Notice(UiText.Get(failure.Message));
        }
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
        Button Row(SettingToggle preference, string key, string label, string description, string icon)
        {
            var row = SettingsChanges.Switch("Setting" + key, label, description, icon, preference, surface, page, () =>
            {
                if (key == "shellEnabled") Show(preference.Enabled);
                surface.ToolsChanged();
            });
            row.MinHeight = 80;
            row.VerticalContentAlignment = VerticalAlignment.Center;
            return row;
        }
        page.Body.Children.Clear();
        main = Row(devices.Tools, "shellEnabled", "Enable Shell Tools", "Allow the model to execute shell commands via remote servers", RoundedIcons.Terminal);
        var confirm = Row(devices.Confirmation, "shellConfirmEnabled", "Confirm Shell Actions",
            "Ask before the assistant runs commands or writes files, including on this computer", ShellDeviceIcons.Shield);
        confirm.CornerRadius = new CornerRadius(5, 5, 24, 24);
        approval = new DesktopSettingsReveal(confirm, devices.Tools.Enabled, surface.ReducedMotion);
        page.Body.Children.Add(DesktopSettingsPage.Group("Shell", main, approval));
        var local = Row(devices.Local, "localShellEnabled", "Enable Local Shell", ExecutionPlatform.Current.LocalShellHint,
            RoundedIcons.Terminal);
        var section = new StackPanel { Spacing = page.Body.Spacing };
        section.Children.Add(DesktopSettingsPage.Group("Local Shell", local));
        RenderDevices(page, section);
        details = new DesktopSettingsReveal(section, devices.Tools.Enabled, surface.ReducedMotion);
        page.Body.Children.Add(details);
        Show(devices.Tools.Enabled);
    }

    private void RenderDevices(Page page, StackPanel section)
    {
        var rows = new List<Control>();
        foreach (var device in devices.Read()) rows.Add(DeviceRow(device));
        if (rows.Count == 0)
        {
            var empty = Page.Empty("SettingsNoDevices", UiText.Get("No devices configured"), "", ShellDeviceIcons.Devices, compactLabels: false);
            var icon = ((Grid)empty.Content!).Children[0];
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Muted"));
            rows.Add(empty);
        }
        rows.Add(Page.Add("SettingsAddDevice", "Add Device", () => { if (Current()) EditDevice(null); }));
        section.Children.Add(Page.Group("Devices", rows.ToArray()));

        bool Current() => surface.IsCurrent(page) && devices.Tools.Enabled;

        Control DeviceRow(ShellDeviceEntry device)
        {
            string protocol = device.Ssh != null ? "SSH" : "Conch";
            string name = device.Name;
            bool Exists() => Current() && devices.Current(device);
            var more = MaterialControls.IconButton("ShellDeviceOptions", UiText.Get("Options"),
                SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            void Menu()
            {
                if (!Exists()) return;
                var opened = device;
                surface.ShowMenu(more, [
                    new("EditShellDevice", UiText.Get("Edit"), RoundedIcons.Edit, () => { if (Current() && devices.Current(opened)) EditDevice(opened); }),
                    new("DeleteShellDevice", UiText.Get("Delete"), RoundedIcons.Delete, async () =>
                    {
                        if (!Current() || !devices.Current(opened)) return;
                        string message = UiText.Get("Are you sure you want to delete \"%1$s\"?").Replace("%1$s", name);
                        try
                        {
                            var deletion = devices.PrepareDeletion(opened);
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
            var toggle = MaterialControls.Switch("DeviceEnabled", name, device.Enabled, on =>
            {
                if (!Exists()) return Task.FromResult(false);
                try
                {
                    if (on && !device.Configured)
                    {
                        // An older or locked record may have no usable credential.
                        EditDevice(device, enableOnSave: true);
                        return Task.FromResult(false);
                    }
                    device = devices.SetEnabled(device, on);
                    surface.ToolsChanged();
                    return Task.FromResult(true);
                }
                catch (Exception error) { surface.Notice(UiText.Get(error.Message)); return Task.FromResult(false); }
            }, fullSize: true);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { toggle, more } };
            var row = Page.Row(protocol == "SSH" ? "SettingsSshDevice" : "SettingsDevice", name,
                device.Description, ShellDeviceIcons.Devices, () => { if (Exists()) EditDevice(device); }, actions);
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
