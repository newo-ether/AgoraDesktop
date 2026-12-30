using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

internal static class SettingPromptDialog
{
    public static async Task EditAsync(ISettingsSurface surface, Page page,
        string name, string title, string initial, Action<string> apply, bool required = false)
    {
        if (!surface.IsCurrent(page)) return;
        var dialog = new MaterialPageDialog(UiText.Get(title), surface.ReducedMotion);
        var input = new MaterialPlainTextField { Name = name, Text = initial, FontSize = 16, LineHeight = 24, VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 180, MaxHeight = Math.Clamp(surface.ClientHeight - 260, 180, 320),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(16) };
        var save = MaterialControls.DialogAction("Save", "Save" + name);
        var cancel = MaterialControls.DialogAction("Cancel", "Cancel" + name);
        if (required)
        {
            save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            input.TextChanging += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) =>
        {
            if (!save.IsLoaded || !dialog.Section.IsHitTestVisible || !surface.IsCurrent(page)) return;
            try { apply(input.Text ?? ""); dialog.Dismiss("saved"); }
            catch (Exception failure) { surface.Notice(failure.Message); }
        };
        dialog.Section.Children.Add(new MaterialOutlinedField(UiText.Get("Prompt"), input));
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, input);
    }
}
