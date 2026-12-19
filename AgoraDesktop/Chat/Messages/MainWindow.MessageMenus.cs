using System;
using System.Collections.Generic;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebMoreMenu? _moreMenu;

    private void OpenMessageMenu(Control anchor, IEnumerable<WebMenuItem> entries, bool above = false, Action? onClosed = null, Point? at = null)
    {
        if (_moreMenu is not null || (_pageDialog is not null && !_pageDialog.IsVisualAncestorOf(anchor))) return;
        var restore = FocusManager?.GetFocusedElement();
        var menu = new WebMoreMenu(anchor, entries, ReducedMotion, action =>
        {
            if (_moreMenu is not { } current) return;
            Shell.Children.Remove(current); _moreMenu = null;
            UpdateOverlayInput();
            if (anchor.IsAttachedToVisualTree()) anchor.Focus(); else restore?.Focus();
            onClosed?.Invoke();
            action?.Invoke();
        }, above, point: at);
        _moreMenu = menu; menu.ZIndex = 30;
        UpdateOverlayInput();
        Grid.SetRow(menu, 1);
        menu.Focusable = true;
        Shell.Children.Add(menu);
        menu.Focus();
    }

    private WebMenuItem[] UserMenuEntries(StoredMessage row) =>
    [
        new("CopyMessage", "Copy", CopyGeometry, async () => await CopyMessageAsync(row),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("EditMessage", "Edit", EditGeometry, async () => await EditRowAsync(row), MessageCommandsEnabled(row)),
        new("SelectMessageText", "Select Text", RoundedIcons.SelectAll,
            () => ShowSelectableText(StringValue(row.Payload.Element, "text")),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("MessageInfo", "Info", InfoGeometry, () => ShowMessageInfo(row)),
        new("DeleteMessage", "Delete", DeleteGeometry, async () =>
        {
            if (_graph is { } graph) await DeleteMessageAsync(row, row, graph);
        }, MessageMutationAllowed(row), true)
    ];
}
