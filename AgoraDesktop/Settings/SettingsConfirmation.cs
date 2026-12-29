using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal static class SettingsConfirmation
{
    public static async Task<bool> ShowAsync(ISettingsSurface surface, string title, string body, string cancelText, string confirmText,
        Func<WebPageDialog, Control, Task<string?>>? present = null)
    {
        var dialog = new WebPageDialog(title, surface.ReducedMotion);
        var message = new TextBlock { Text = body, FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        message.Bind(TextBlock.ForegroundProperty, message.GetResourceObservable("Muted"));
        var cancel = MaterialControls.DialogAction(cancelText, "CancelMcp" + confirmText);
        var confirm = MaterialControls.DialogAction(confirmText, "ConfirmMcp" + confirmText);
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("yes");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(message); dialog.Section.Children.Add(dialog.Footer);
        return await (present ?? surface.ShowAsync)(dialog, cancel) == "yes";
    }
}
