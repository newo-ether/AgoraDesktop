using Agora.Runtime.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteProjectionReuseTests
{
    private static readonly string Pair = new('a', 64);

    [Fact]
    public void DeltaAndReplayReuseUnchangedRowsAndRespectExternalCommits()
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        Send(store, "c", "a");
        var root = store.ShareSync(Pair, "c", true);
        SyncChat Snapshot() => Assert.IsType<SyncChat>(store.ExportSyncRoot(Pair, root, null, true));
        var first = Snapshot();
        var old = first.Messages.Single(m => m.Text == "final");
        Assert.Same(old, Snapshot().Messages.Single(m => m.Id == old.Id));
        Send(store, "c", "b", "aanswer", "arun");
        var next = Snapshot();
        Assert.Equal(4, next.Messages.Count);
        Assert.Same(old, next.Messages.Single(m => m.Id == old.Id));
        Assert.False(store.ApplySync(Pair, next, true));
        using var writer = Open(path);
        const string edit = "UPDATE messages SET payload=json_set(payload,'$.text','changed') WHERE id='auser';";
        Sql(writer, "BEGIN;" + edit + "ROLLBACK;");
        Assert.Same(old, Snapshot().Messages.Single(m => m.Id == old.Id));
        Sql(writer, edit);
        var revised = Snapshot();
        Assert.Contains(revised.Messages, m => m.Text == "changed");
        Assert.DoesNotContain(revised.Messages, m => m.Id == old.Id);
        using var fresh = new SqliteConversationStore(path);
        Assert.Equal(revised.Messages, fresh.ExportSyncRoot(Pair, root, null, true)!.Messages);
    }

    [Fact]
    public void AnUnchangedRunMustReinspectAttachmentBytes()
    {
        using var store = new SqliteConversationStore(SqliteConversationTreeTests.PrivatePath());
        var tree = SqliteConversationTreeTests.Tree();
        Assert.True(store.ApplySync(Pair, tree, true));
        SyncChat Snapshot() => Assert.IsType<SyncChat>(store.ExportSyncRoot(Pair, tree.Root, null, true));
        var first = Snapshot();
        var media = Assert.Single(first.Blobs!);
        var bytes = File.ReadAllBytes(media.Path);
        var modified = File.GetLastWriteTimeUtc(media.Path);
        File.WriteAllBytes(media.Path, bytes.Select(b => (byte)(b ^ 1)).ToArray());
        File.SetLastWriteTimeUtc(media.Path, modified);
        var lost = Snapshot();
        Assert.Equal(media with { Path = "" }, Assert.Single(lost.Blobs!));
        Assert.Equal(first.Messages, lost.Messages);
        File.WriteAllBytes(media.Path, bytes);
        Assert.Equal(media, Assert.Single(Snapshot().Blobs!));
    }
}
