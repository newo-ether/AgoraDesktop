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
    private MaterialMoreMenu? _moreMenu;

    private void OpenMessageMenu(Control anchor, IEnumerable<MaterialMenuItem> entries, bool above = false, Action? onClosed = null, Point? at = null)
    {
        if (_moreMenu is not null || (_pageDialog is not null && !_pageDialog.IsVisualAncestorOf(anchor))) return;
        var restore = FocusManager?.GetFocusedElement();
        MaterialMoreMenu? menu = null;
        menu = new MaterialMoreMenu(anchor, entries, ReducedMotion, action =>
        {
            if (_moreMenu is not { } current || !ReferenceEquals(current, menu)) return;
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

    private MaterialMenuItem[] UserMenuEntries(StoredMessage row) =>
    [
        new("CopyMessage", UiText.Get("Copy"), CopyGeometry, async () => await CopyMessageAsync(row),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("EditMessage", UiText.Get("Edit"), EditGeometry, async () => await EditRowAsync(row), MessageCommandsEnabled(row)),
        new("SelectMessageText", UiText.Get("Select Text"), RoundedIcons.SelectAll,
            () => ShowSelectableText(StringValue(row.Payload.Element, "text")),
            !string.IsNullOrWhiteSpace(StringValue(row.Payload.Element, "text"))),
        new("MessageInfo", UiText.Get("Info"), InfoGeometry, () => ShowMessageInfo(row)),
        new("DeleteMessage", UiText.Get("Delete"), DeleteGeometry,
            async () => await DeleteMessageAsync(row, row), MessageMutationAllowed(row), true)
    ];

    private void ShowSelectableText(string text)
    {
        DetailLayer.Open(UiText.Get("Select Text"));
        var body = Body(text);
        body.FontSize = 14;
        DetailContent.Children.Add(body);
    }
}
