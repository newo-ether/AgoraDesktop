using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;

namespace AgoraDesktop;

internal sealed class PageMenus(Panel Shell, PageDialogs dialogs, Func<bool> reduced, Action UpdateOverlayInput)
{
    internal ContextUsageMenu? Context { get; private set; }
    internal MaterialMoreMenu? Current { get; private set; }

    internal void Open(Control anchor, IEnumerable<MaterialMenuItem> entries, bool above = false, Action? onClosed = null, Point? at = null)
    {
        if (Current is not null || (dialogs.Current is not null && !dialogs.Current.IsVisualAncestorOf(anchor))) return;
        var restore = TopLevel.GetTopLevel(Shell)?.FocusManager?.GetFocusedElement();
        MaterialMoreMenu? menu = null;
        menu = new MaterialMoreMenu(anchor, entries, reduced(), action =>
        {
            if (Current is not { } current || !ReferenceEquals(current, menu)) return;
            Shell.Children.Remove(current); Current = null;
            UpdateOverlayInput();
            if (anchor.IsAttachedToVisualTree()) anchor.Focus(); else restore?.Focus();
            onClosed?.Invoke();
            action?.Invoke();
        }, above, point: at);
        Current = menu; menu.ZIndex = 30;
        UpdateOverlayInput();
        Grid.SetRow(menu, 1);
        menu.Focusable = true;
        Shell.Children.Add(menu);
        menu.Focus();
    }

    internal void ShowContext(Control anchor, Func<ContextUsage> usage)
    {
        if (dialogs.Current != null || Current != null) return;
        var content = new ContextUsageMenu(usage(), reduced());
        Context = content;
        var menu = new MaterialMoreMenu(anchor, [], reduced(), _ =>
        {
            if (Context != content || Current is not { } current) return;
            Shell.Children.Remove(current);
            Current = null;
            Context = null;
            UpdateOverlayInput();
            anchor.Focus();
        }, above: true, content: content);
        Current = menu;
        menu.ZIndex = 30;
        UpdateOverlayInput();
        Grid.SetRow(menu, 1);
        Shell.Children.Add(menu);
        menu.Focusable = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (Current == menu) menu.Focus();
        }, DispatcherPriority.Loaded);
    }
}
