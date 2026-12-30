using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed record SettingsConfirmation(MaterialPageDialog Dialog, Control Focus, string Accepted)
{
    public async Task<bool> ShowAsync(Func<MaterialPageDialog, Control, Task<string?>> present) =>
        await present(Dialog, Focus) == Accepted;

    public static SettingsConfirmation Compact(bool reduced, string title, string body, string cancelText, string confirmText)
    {
        var dialog = new MaterialPageDialog(title, reduced);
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

    public static SettingsConfirmation Destructive(bool reduced, string title, string message, string action,
        string cancelText = "Cancel", string name = "ShellDialog")
    {
        var dialog = new MaterialPageDialog(UiText.Get(title), reduced);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = MaterialControls.DialogAction(UiText.Get(cancelText), "Cancel" + name);
        var accept = MaterialControls.DialogAction(UiText.Get(action), "Confirm" + name);
        accept.Bind(Button.ForegroundProperty, accept.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => dialog.Dismiss("confirm");
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        return new(dialog, cancel, "confirm");
    }
}

// Back, sidebar navigation and closing Settings must consult the same unsaved
// editor. Successful Save releases the draft before returning to the list.
internal sealed class SettingsDraft(DesktopSettingsPage page, ISettingsSurface surface, string name, Func<bool> dirty)
{
    private bool asking;
    internal bool Saving { get; set; }

    internal bool GuardNavigation(Action leave)
    {
        if (Saving || asking || !surface.IsCurrent(page) || surface.DialogOpen || surface.MenuOpen) return true;
        if (!dirty()) return false;
        _ = ConfirmAsync(leave);
        return true;
    }

    private async Task ConfirmAsync(Action leave)
    {
        asking = true;
        try
        {
            var dialog = SettingsConfirmation.Destructive(surface.ReducedMotion, "Discard Changes?",
                UiText.Get("Your changes have not been saved."), "Discard", name: name + "Discard");
            if (!await dialog.ShowAsync(surface.ShowAsync) || page.Draft != this || !surface.IsCurrent(page)) return;
            page.Draft = null;
            leave();
        }
        finally { asking = false; }
    }
}
