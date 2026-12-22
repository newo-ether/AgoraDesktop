using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteRelinkTests
{
    [Fact]
    public void RepeatedStopAndShareRetainsOneTreeAndRequiresLocalConsent()
    {
        string pair = new('a', 64);
        var path = SqliteConversationTreeTests.PrivatePath();
        using var a = new SqliteConversationStore(SqliteConversationTreeTests.PrivatePath());
        var tree = SqliteConversationTreeTests.Tree();
        a.ApplySync(pair, tree);
        var id = a.SharedSync(pair).Single().Key;
        string target;
        using (var b = new SqliteConversationStore(path))
        {
            b.ApplySync(pair, tree);
            target = b.SharedSync(pair).Single().Key;
            b.UnshareSync(pair, target);
        }
        using var peer = new SqliteConversationStore(path);
        a.UnshareSync(pair, id);
        string next = a.ShareSync(pair, id);
        var once = a.ExportSync(pair).Single();
        Assert.False(peer.CanReceiveFull(pair, next));
        Assert.Throws<InvalidDataException>(() => peer.ApplySync(pair, once));
        Assert.Empty(peer.SharedSync(pair));
        Assert.Equal(next, peer.ShareSync(pair, target));
        peer.ApplySync(pair, once);
        Assert.Throws<InvalidDataException>(() => peer.ApplySync(pair, tree));
        a.UnshareSync(pair, id);
        a.ShareSync(pair, id);
        var skipped = a.ExportSync(pair).Single();
        a.UnshareSync(pair, id);
        var latest = a.ShareSync(pair, id);
        var incoming = a.ExportSync(pair).Single();
        peer.SetSyncPaused(pair, target, true);
        Assert.False(peer.CanReceiveFull(pair, latest));
        Assert.Throws<InvalidDataException>(() => peer.ApplySync(pair, incoming));
        peer.SetSyncPaused(pair, target, false);
        peer.ApplySync(pair, incoming);
        peer.ApplySync(pair, incoming);
        Assert.Throws<InvalidDataException>(() => peer.ApplySync(pair, skipped));
        Assert.Equal(target, peer.SyncConversationId(pair, latest));
        Assert.Equal(target, Assert.Single(peer.ReadConversations()).Id);
        var merged = peer.ExportSync(pair).Single();
        Assert.Equal(tree.Messages.Select(m => m.Id).Order(), merged.Messages.Select(m => m.Id).Order());
        Assert.Single(merged.Blobs!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PairAgainRetainsOneGraphAndBranches(bool simultaneous)
    {
        string first = new('a', 64), next = new('b', 64);
        var path = SqliteConversationTreeTests.PrivatePath();
        using var a = new SqliteConversationStore(SqliteConversationTreeTests.PrivatePath());
        var tree = SqliteConversationTreeTests.Tree();
        a.ApplySync(first, tree);
        var id = a.SharedSync(first).Single().Key;
        string target;
        using (var b = new SqliteConversationStore(path))
        {
            b.ApplySync(first, tree);
            target = b.SharedSync(first).Single().Key;
            b.ForgetSync(first);
        }
        a.ForgetSync(first);
        using var peer = new SqliteConversationStore(path);
        Assert.Empty(peer.SharedSync(first));
        Assert.ThrowsAny<Exception>(() => peer.ApplySync(first, tree));
        var root = a.ShareSync(next, id);
        Assert.NotEqual(tree.Root, root);
        if (simultaneous) Assert.Equal(root, peer.ShareSync(next, target));
        var outgoing = a.ExportSync(next).Single();
        peer.ApplySync(next, outgoing);
        peer.ApplySync(next, outgoing);
        Assert.Equal(target, Assert.Single(peer.ReadConversations()).Id);
        Assert.Equal(target, peer.SyncConversationId(next, root));
        var graph = peer.ReadSnapshot(target)!;
        Assert.Equal(2, graph.Runs.Count);
        Assert.Equal(5, graph.Messages.Count);
        Assert.Single(peer.ExportSync(next).Single().Blobs!);
        a.ForgetSync(next);
        peer.ForgetSync(next);
        string third = new('c', 64);
        var reverse = peer.ShareSync(third, target);
        a.ApplySync(third, peer.ExportSync(third).Single());
        Assert.Equal(id, a.SyncConversationId(third, reverse));
        Assert.Throws<InvalidDataException>(() => a.ApplySync(third, tree with { Root = new string('d', 64) }));
        var copy = a.SaveSyncCopy(third, id);
        Assert.NotEqual(reverse, a.ShareSync(third, copy));
        Assert.Equal(2, a.ReadConversations().Count);
    }
}
