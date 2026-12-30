using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using static AgoraDesktop.PeerSettingsLabels;

namespace AgoraDesktop;

public partial class MainWindow : IPeerHost
{
    private PeerConversationActions? _peerChats;
    private PeerConversationActions PeerChats => _peerChats ??= new(Peers, this, ComposerHost,
        () => _pageDialog, () => ComposerLocked, IsSubmitting, _runtime.TaskSource,
        () => _capsules.AgentParent ?? _conversationId, () => SelectConversation(null),
        () => ReloadAsync(), UpdateDrawerSyncLabels);
    IPeerConversationActions IPeerHost.Conversations => PeerChats;
    private PeerWindowSession? _peers;
    private PeerWindowSession Peers => _peers ??= new(_runtime, this);
    internal Task PendingPeerSettingsActions => Peers.Actions.Pending;
    private void ClearPeerSettings() => _peers?.ClearPage();
    private void RenderPeerSync(DesktopSettingsPage page) => Peers.Render(page);

    void IPeerHost.PeerHistoryChanged()
    {
        OnStoreChanged("");
        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsDestination == "sync" && !_closingRuntime && !_windowClosed) Peers.View?.RefreshChats?.Invoke();
        });
    }

    void IPeerHost.PeerStatusChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed || _closingRuntime) return;
        UpdateDrawerSyncLabels();
        if (_settingsDestination == "sync" && _settingsPage is { } page) Peers.Refresh(page);
    });

    private void UpdateDrawerSyncLabels()
    {
        foreach (var row in ConversationList.Children.OfType<ConversationRow>())
            if (row.Tag is string id)
                row.SetPeerStatus(Peers.Service?.Details(id) is { } state ? PeerStateLabel(state) : "");
    }
}
