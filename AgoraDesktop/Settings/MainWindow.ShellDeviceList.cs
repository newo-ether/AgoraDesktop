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
            rows.Add(DeviceRow("Conch", device.Name, device.Description, () => EditDevice(device),
                () => _runtime.ConchConfigurations.Contains(device), () => _runtime.RemoveConch(device.Id)));
        foreach (var device in _runtime.SshConfigurations)
            rows.Add(DeviceRow("SSH", device.Name, device.Description, () => EditDevice(null, device),
                () => _runtime.SshConfigurations.Contains(device), () => _runtime.RemoveSsh(device.Id)));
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

        Control DeviceRow(string protocol, string name, string description, Action edit, Func<bool> exists, Action remove)
        {
            var more = MaterialControls.IconButton("ShellDeviceOptions", UiText.Get("Options"),
                SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            void Menu()
            {
                if (!Current() || !exists()) return;
                OpenMessageMenu(more, [
                    new("EditShellDevice", UiText.Get("Edit"), RoundedIcons.Edit, () => { if (Current() && exists()) edit(); }),
                    new("DeleteShellDevice", UiText.Get("Delete"), RoundedIcons.Delete, async () =>
                    {
                        if (!Current() || !exists()) return;
                        string message = UiText.Get("Are you sure you want to delete \"%1$s\"?").Replace("%1$s", name);
                        if (!await ShellConfirmAsync("Delete Shell Device?", message, "Delete", "Cancel") ||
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
            var row = Page.Row(protocol == "SSH" ? "SettingsSshDevice" : "SettingsDevice", name,
                description, ShellDeviceIcons.Devices, Menu, more);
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

    private async Task<bool> ShellConfirmAsync(string title, string message, string action, string cancelText)
    {
        var dialog = new WebPageDialog(UiText.Get(title), ReducedMotion);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = PageDialogAction(UiText.Get(cancelText), "CancelShellDialog");
        var accept = PageDialogAction(UiText.Get(action), "ConfirmShellDialog");
        accept.Bind(Button.ForegroundProperty, accept.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => dialog.Dismiss("confirm");
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, cancel) == "confirm";
    }
}
