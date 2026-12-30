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
    private MaterialPageDialog? _pageDialog;

    private async Task<string?> OpenPageDialogAsync(MaterialPageDialog dialog, Control? initialFocus = null)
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

    private async Task<bool> ConfirmDestructiveActionAsync(string title, string message, string action, string cancelText,
        Func<MaterialPageDialog, Control, Task<string?>>? present = null)
    {
        var question = SettingsConfirmation.Destructive(ReducedMotion, title, message, action, cancelText);
        return await question.ShowAsync(present ?? OpenPageDialogAsync);
    }
}
