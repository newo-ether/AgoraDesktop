using Agora.Execution.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SyncIdentityLossTests
{
    [Fact]
    public async Task UnreadableCredentialRequiresExplicitForgetAndReleasesLocalGraphsOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        string pair = new('c', 64);
        using var local = new SqliteConversationStore(DatabasePath());
        using var peer = new SqliteConversationStore(DatabasePath());
        Send(local, "chat", "a");
        var root = local.ShareSync(pair, "chat");
        var stale = Assert.Single(local.ExportSync(pair));
        peer.ApplySync(pair, stale);
        peer.ApplySyncState(pair, root, local.ReadSyncStates(pair)[root]);
        Send(local, "chat", "b", "aanswer", "arun");
        peer.TrashSync(pair, Assert.Single(peer.ReadConversations()).Id);
        local.ApplySyncState(pair, root, peer.ReadSyncStates(pair)[root]);
        var recovery = Assert.Single(local.ListSyncItems(pair), item => item.Recovery);
        string folder = Directory.CreateDirectory(DatabasePath() + ".pair").FullName;
        string path = Path.Combine(folder, "device.v1");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        using var service = new PeerSyncService(local, folder);
        Assert.True(service.IdentityUnavailable);
        Assert.False(service.Paired);
        Assert.True(File.Exists(path));
        Assert.Empty(local.ReadConversations());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InviteAsync("192.0.2.1"));
        service.Forget();
        Assert.False(File.Exists(path));
        Assert.False(service.IdentityUnavailable);
        Assert.Equal(2, local.ReadConversations().Count);
        Assert.Equal(4, local.ReadSnapshot("chat")!.Messages.Count);
        Assert.Equal(2, local.ReadSnapshot(recovery.Id)!.Messages.Count);
        Assert.Empty(local.ExportSync(pair));
        Assert.False(local.CanSyncRoot(pair, root));
        Assert.Throws<InvalidDataException>(() => local.ApplySync(pair, stale));
        Assert.NotEqual(root, local.ShareSync(new string('b', 64), "chat"));
    }
}
