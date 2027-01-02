using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static AgoraDesktop.PeerSettingsLabels;

namespace AgoraDesktop;

// Peer callbacks may arrive off the UI thread. Keep the transport for the
// window lifetime, resolving the current page only when the UI work runs.
internal sealed class PeerNavigation(
    Window host, ISettingsSurface surface, DrawerList list, Func<DesktopSettingsPage?> current,
    Action invalidateHistory, Func<PeerNavigation, PeerWindowSession> connect,
    Func<PeerWindowSession, Action, PeerConversationActions> actions)
{
    private PeerConversationActions? chats;
    private PeerWindowSession? session;
    internal PeerWindowSession Session => session ??= connect(this);
    internal PeerConversationActions Chats => chats ??= actions(Session, RefreshRows);
    internal IClipboard? Clipboard => host.Clipboard;
    internal IStorageProvider StorageProvider => host.StorageProvider;

    internal static bool Owns(string destination, string parent) =>
        destination == "sync" || destination == "management-editor" && parent == "sync";

    internal void Leave(string destination, string parent)
    {
        if (Owns(destination, parent)) session?.ClearPage();
    }

    internal void HistoryChanged()
    {
        invalidateHistory();
        Dispatcher.UIThread.Post(() =>
        {
            if (!surface.Closing && current() != null) Session.View?.RefreshChats?.Invoke();
        });
    }

    internal void StatusChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (surface.Closing) return;
        RefreshRows();
        if (current() is { } page) Session.Refresh(page);
    });

    internal void RefreshRows()
    {
        foreach (var row in list.Children.OfType<ConversationRow>())
            if (row.Tag is string id)
                row.SetPeerStatus(Session.Service?.Details(id) is { } state ? PeerStateLabel(state) : "");
    }
}
