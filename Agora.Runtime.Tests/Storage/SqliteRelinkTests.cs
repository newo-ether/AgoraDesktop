using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SqliteRelinkTests
{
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
