using Agora.Execution;
using static AgoraDesktop.UiText;
using Avalonia.Automation;
using Avalonia.Layout;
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

internal sealed class PageDialogs(Panel Shell, Action UpdateOverlayInput, Action tryEditor)
{
    internal MaterialPageDialog? Current { get; private set; }
    internal bool Submitting { get; set; }

    internal async Task<string?> OpenAsync(MaterialPageDialog dialog, Control? initialFocus = null)
    {
        if (Current is not null) return null;
        var restore = TopLevel.GetTopLevel(Shell)?.FocusManager?.GetFocusedElement();
        Current = dialog;
        UpdateOverlayInput();
        dialog.ZIndex = 20;
        Grid.SetRow(dialog, 1);
        Shell.Children.Add(dialog);
        dialog.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Current, dialog)) (initialFocus ?? dialog.Footer.Children.FirstOrDefault() ?? dialog).Focus();
        }, DispatcherPriority.Loaded);
        try { return await dialog.Completion; }
        finally
        {
            Shell.Children.Remove(dialog);
            Current = null;
            UpdateOverlayInput();
            restore?.Focus();
            Dispatcher.UIThread.Post(tryEditor, DispatcherPriority.Background);
        }
    }
}
