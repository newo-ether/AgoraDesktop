using System;
using System.Collections.Generic;
using Agora.Execution;
using Avalonia.Controls;

namespace AgoraDesktop;

internal readonly record struct DrawerPage(
    ChatCatalog Catalog, string Selected, bool Expanded, bool Reduced, bool Transitioning);

// Search and catalog results must mount through the same viewport before the
// empty state is evaluated. Read page state again after mounting the rows.
internal sealed class DrawerView(
    Window host, DrawerList list, ScrollViewer scroll, TextBox search, TextBlock empty, Func<DrawerPage> current)
{
    internal Window Host => host;
    internal DrawerList List => list;
    internal ScrollViewer Scroll => scroll;
    internal DrawerPage Page => current();
    internal string Query => search.Text?.Trim() ?? "";

    internal void BeginSearch() => empty.IsVisible = false;

    internal void Publish(IReadOnlyList<DrawerListEntry> entries, Action updateViewport)
    {
        list.SetRows(entries);
        updateViewport();
        empty.IsVisible = entries.Count == 0 && Page.Expanded;
    }
}
