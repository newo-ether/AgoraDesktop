using Agora.Execution.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerInventoryTests
{
    private static string Key(int index) => index.ToString("x64");

    [Fact]
    public void BoundedPagesReachTheTailDespitePermanentFailuresAndInterruptedAttempts()
    {
        var inventory = new PeerInventory();
        var keys = Enumerable.Range(0, 263).Select(Key).Reverse().ToArray();
        Assert.Empty(inventory.Page([]));
        Assert.Equal(Key(0), inventory.Page(keys).First());
        // The first attempt failed. No receipt or completed page is needed to rotate.
        Assert.Equal(Enumerable.Range(1, 128).Select(Key), inventory.Page(keys));
        Assert.Equal(Enumerable.Range(129, 128).Select(Key), inventory.Page(keys));
        Assert.Equal(Enumerable.Range(257, 6).Select(Key), inventory.Page(keys).Take(6));
        Assert.Equal(new[] { Key(0), Key(17) }, inventory.Page([Key(17), Key(0)]));
        Assert.Equal(new[] { Key(20), Key(1) }, inventory.Page([Key(1), Key(20)]));
    }

    [Fact]
    public void RejectDuplicateAndOversizeInventoriesWhileKeepingOtherPagesCached()
    {
        var seen = new HashSet<string>();
        PeerInventory.Accept(seen, Key(0));
        Assert.Throws<InvalidDataException>(() => PeerInventory.Accept(seen, Key(0)));
        for (int i = 1; i < 128; i++) PeerInventory.Accept(seen, Key(i));
        Assert.Throws<InvalidDataException>(() => PeerInventory.Accept(seen, Key(128)));
        var inventory = new PeerInventory();
        for (int i = 0; i < 130; i++) inventory.Receipts[Key(i)] = Key(i);
        inventory.Prune(Enumerable.Range(1, 129).Select(Key));
        Assert.Equal(129, inventory.Receipts.Count);
        Assert.False(inventory.Receipts.ContainsKey(Key(0)));
    }
}
