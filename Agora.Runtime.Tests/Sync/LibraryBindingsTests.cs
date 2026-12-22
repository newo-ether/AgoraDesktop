using Agora.Execution;
using Agora.Execution.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public class LibraryBindingsTests
{
    private static readonly string Pair = new('b', 64);
    private static string Folder() => Directory.CreateDirectory(Path.Combine(TestStorage.Root, Guid.NewGuid().ToString("N"))).FullName;

    private static (LibraryJournal, LibraryJournal) Activate(LibraryGrants a, LibraryGrants b)
    {
        a.Set(Pair, 2, true);
        b.Set(Pair, 2, true);
        var left = a.Controls(Pair);
        var right = b.Controls(Pair);
        a.Agree(Pair, 0, left, right);
        b.Agree(Pair, 1, right, left);
        return (Assert.Single(a.Agree(Pair, 0, a.Controls(Pair), b.Controls(Pair))),
            Assert.Single(b.Agree(Pair, 1, b.Controls(Pair), a.Controls(Pair))));
    }

    private static void Transfer(LibraryJournal from, LibraryJournal to, LibraryRow row)
    {
        foreach (string address in from.Codec.Refs(row.State))
            to.Codec.Put(address[0] - '0', from.Codec.Load(address));
        to.Receive(row.Id, row.State);
        from.Ack(row.Id, from.Revision(row));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReauthorizeWithRetainedNativeFiles(bool rename)
    {
        await using var source = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        source.Skills.Create("writing.md", "body");
        string dir = Folder(), other = Folder();
        var owner = new LibraryNative(source, dir);
        var a = new LibraryGrants(dir, owner);
        var b = new LibraryGrants(other, new LibraryNative(target, other));
        var (x, y) = Activate(a, b);
        x.Scan();
        var first = Assert.Single(x.Page());
        Transfer(x, y, first);
        a.Set(Pair, 2, false);
        a.Set(Pair, 2, true);
        var left = a.Controls(Pair);
        var right = b.Controls(Pair);
        Assert.Empty(a.Agree(Pair, 0, left, right));
        Assert.Empty(b.Agree(Pair, 1, right, left));
        Assert.Null(a.Controls(Pair)[1][1]);
        Assert.True(b.Enabled(Pair, 2));
        Assert.Equal(1, b.Status(Pair, 2));
        Assert.Null(b.Controls(Pair)[1][1]);
        Assert.NotEqual((byte[])right[1][0]!, (byte[])b.Controls(Pair)[1][0]!);
        Assert.Throws<InvalidDataException>(() => b.Guarded(y, () => y.Page()));
        Assert.Throws<InvalidDataException>(() => a.Guarded(x, () => x.Page()));
        if (rename) target.Skills.Edit("writing.md", "rename", newName: "guide.md");
        var restarted = new LibraryGrants(dir, owner);
        var (u, v) = Activate(restarted, b);
        Assert.NotEqual(x.Codec.Folder, u.Codec.Folder);
        u.Scan();
        v.Scan();
        var local = Assert.Single(u.Page());
        var peer = Assert.Single(v.Page());
        Assert.Equal(first.Id, local.Id);
        Assert.Equal(first.Id, peer.Id);
        Transfer(u, v, local);
        Transfer(v, u, peer);
        Assert.Single(source.Skills.List());
        Assert.Single(target.Skills.List());
        if (rename)
        {
            var review = restarted.Review(Pair, 2)!;
            Assert.Equal(1, review.Count);
            Assert.True(restarted.Resolve(Pair, 2, review, peer.Base));
            Transfer(u, v, Assert.Single(u.Page()));
            Assert.Equal("guide.md", Assert.Single(source.Skills.List()).Name);
            Assert.Equal("guide.md", Assert.Single(target.Skills.List()).Name);
        }
        Assert.Empty(u.Reviews());
        Assert.Empty(v.Reviews());
        restarted.Forget(Pair);
        b.Set(Pair, 2, false);
        var (fresh, _) = Activate(restarted, b);
        fresh.Scan();
        Assert.NotEqual(first.Id, Assert.Single(fresh.Page()).Id);
    }

    [Fact]
    public async Task StoppedLegacyGrantMigratesByHandleAndNeverByNameOrContent()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string dir = Folder();
        var owner = new LibraryNative(runtime, dir);
        runtime.Skills.Create("old.md", "body");
        object[] scope = [1, Convert.FromHexString(Pair), 2, PeerIdentity.Random(), PeerIdentity.Random()];
        string old = Path.Combine(dir, Pair, Wire.Hex(Wire.Hash(Wire.Pack(scope))));
        var previous = new LibraryJournal(new LibraryCodec(old, scope, 2), 0, owner);
        previous.Scan();
        var original = Assert.Single(previous.Page());
        runtime.Skills.Edit("old.md", "rename", newName: "renamed.md");
        runtime.Skills.Create("old.md", "body");
        var grants = new LibraryGrants(dir, owner);
        var (current, _) = Activate(grants, new LibraryGrants(Folder(), owner));
        current.Scan();
        var items = current.Page();
        Assert.Equal(2, items.Length);
        Assert.Equal(original.Id, Assert.Single(items, row => row.Key == original.Key).Id);
        Assert.NotEqual(original.Id, Assert.Single(items, row => row.Key != original.Key).Id);
    }
}
