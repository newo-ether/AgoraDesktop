using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// One shared Material context menu for every TextBox and SelectableTextBlock in a window.
public sealed class MaterialTextFieldMenu
{
    private readonly Action<Control, IReadOnlyList<MaterialMenuItem>, Point, Action?> _open;

    public MaterialTextFieldMenu(Window window, Action<Control, IReadOnlyList<MaterialMenuItem>, Point, Action?> open)
    {
        _open = open;
        window.AddHandler(InputElement.ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || e.Source is not Visual source) return;
        var target = FindTextField(source);
        if (target is null) return;
        // Right-click adjusts a text selection after ContextRequested leaves the
        // control, so open the menu once the pointer event has finished.
        if (!e.TryGetPosition(target, out var point))
            point = new Point(0, target.Bounds.Height);
        e.Handled = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (target.IsAttachedToVisualTree()) Open(target, point);
        });
    }

    private static Control? FindTextField(Visual source)
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is TextBox box) return box;
            if (current is SelectableTextBlock text) return text;
        }
        return null;
    }

    private void Open(Control target, Point point)
    {
        if (target is TextBox box)
        {
            int start = box.SelectionStart, end = box.SelectionEnd;
            bool canCut = box.CanCut, canCopy = box.CanCopy, canPaste = box.CanPaste, hasText = !string.IsNullOrEmpty(box.Text);
            void Restore()
            {
                if (!box.IsAttachedToVisualTree()) return;
                if (box.SelectionStart != start) box.SelectionStart = start;
                if (box.SelectionEnd != end) box.SelectionEnd = end;
            }
            MaterialMenuItem[] entries =
            [
                new("TextFieldCut", UiText.Get("Cut"), RoundedIcons.ContentCut, () => box.Cut(), canCut),
                new("TextFieldCopy", UiText.Get("Copy"), RoundedIcons.ContentCopy, () => box.Copy(), canCopy),
                new("TextFieldPaste", UiText.Get("Paste"), RoundedIcons.ContentPaste, () => box.Paste(), canPaste),
                new("TextFieldSelectAll", UiText.Get("Select All"), RoundedIcons.SelectAll, () => box.SelectAll(), hasText)
            ];
            _open(box, entries, point, Restore);
            Restore();
            return;
        }
        if (target is not SelectableTextBlock text) return;
        int textStart = text.SelectionStart, textEnd = text.SelectionEnd;
        bool textCanCopy = text.CanCopy;
        string? content = text.Inlines is { Count: > 0 } inlines ? inlines.Text : text.Text;
        bool textHasContent = !string.IsNullOrEmpty(content);
        void RestoreText()
        {
            if (!text.IsAttachedToVisualTree()) return;
            if (text.SelectionStart != textStart) text.SelectionStart = textStart;
            if (text.SelectionEnd != textEnd) text.SelectionEnd = textEnd;
        }
        MaterialMenuItem[] textEntries =
        [
            new("TextFieldCopy", UiText.Get("Copy"), RoundedIcons.ContentCopy, () => text.Copy(), textCanCopy),
            new("TextFieldSelectAll", UiText.Get("Select All"), RoundedIcons.SelectAll, () => text.SelectAll(), textHasContent)
        ];
        _open(text, textEntries, point, RestoreText);
        RestoreText();
    }
}
