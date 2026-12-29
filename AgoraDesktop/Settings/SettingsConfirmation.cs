using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed record SettingsConfirmation(WebPageDialog Dialog, Control Focus, string Accepted)
{
    public async Task<bool> ShowAsync(Func<WebPageDialog, Control, Task<string?>> present) =>
        await present(Dialog, Focus) == Accepted;

    public static SettingsConfirmation Compact(bool reduced, string title, string body, string cancelText, string confirmText)
    {
        var dialog = new WebPageDialog(title, reduced);
        var message = new TextBlock { Text = body, FontSize = 13, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        message.Bind(TextBlock.ForegroundProperty, message.GetResourceObservable("Muted"));
        var cancel = MaterialControls.DialogAction(cancelText, "CancelMcp" + confirmText);
        var confirm = MaterialControls.DialogAction(confirmText, "ConfirmMcp" + confirmText);
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("yes");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(message); dialog.Section.Children.Add(dialog.Footer);
        return new(dialog, cancel, "yes");
    }

    public static SettingsConfirmation Destructive(bool reduced, string title, string message, string action, string cancelText = "Cancel")
    {
        var dialog = new WebPageDialog(UiText.Get(title), reduced);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = MaterialControls.DialogAction(UiText.Get(cancelText), "CancelShellDialog");
        var accept = MaterialControls.DialogAction(UiText.Get(action), "ConfirmShellDialog");
        accept.Bind(Button.ForegroundProperty, accept.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => dialog.Dismiss("confirm");
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        return new(dialog, cancel, "confirm");
    }
}
