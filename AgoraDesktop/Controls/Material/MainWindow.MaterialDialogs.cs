using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebPageDialog? _pageDialog;

    private async Task<string?> OpenPageDialogAsync(WebPageDialog dialog, Control? initialFocus = null)
    {
        if (_pageDialog is not null) return null;
        var restore = FocusManager?.GetFocusedElement();
        _pageDialog = dialog;
        UpdateOverlayInput();
        dialog.ZIndex = 20;
        Grid.SetRow(dialog, 1);
        Shell.Children.Add(dialog);
        dialog.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_pageDialog, dialog)) (initialFocus ?? dialog.Footer.Children.FirstOrDefault() ?? dialog).Focus();
        }, DispatcherPriority.Loaded);
        try { return await dialog.Completion; }
        finally
        {
            Shell.Children.Remove(dialog);
            _pageDialog = null;
            UpdateOverlayInput();
            restore?.Focus();
            Dispatcher.UIThread.Post(TryOpenMediaEditor, DispatcherPriority.Background);
        }
    }

    private async Task<bool> ShowFieldDialogAsync(string title, Control field, Func<bool>? valid = null, string action = "OK",
        double preferredWidth = 480, double preferredHeight = double.NaN)
    {
        var dialog = new WebPageDialog(UiText.Get(title), ReducedMotion) { PreferredWidth = preferredWidth };
        dialog.Surface.Height = preferredHeight;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelTaskField");
        var save = MaterialControls.DialogAction(action, "SaveTaskField");
        void Validate() => save.IsEnabled = valid?.Invoke() ?? true;
        field.AddHandler(TextBox.TextChangedEvent, (_, _) => Validate());
        field.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => Validate());
        field.AddHandler(Button.ClickEvent, (_, _) => Validate(), handledEventsToo: true);
        Validate();
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => { Validate(); if (save.IsEnabled) dialog.Dismiss("save"); };
        dialog.Section.Children.Add(field);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, field is TextBox ? field : dialog) == "save";
    }

    private async Task<bool> ConfirmDestructiveActionAsync(string title, string message, string action, string cancelText,
        Func<WebPageDialog, Control, Task<string?>>? present = null)
    {
        var dialog = new WebPageDialog(UiText.Get(title), ReducedMotion);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = MaterialControls.DialogAction(UiText.Get(cancelText), "CancelShellDialog");
        var accept = MaterialControls.DialogAction(UiText.Get(action), "ConfirmShellDialog");
        accept.Bind(Button.ForegroundProperty, accept.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => dialog.Dismiss("confirm");
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(accept);
        dialog.Section.Children.Add(dialog.Footer);
        return await (present ?? OpenPageDialogAsync)(dialog, cancel) == "confirm";
    }
}
