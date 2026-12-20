using Agora.Runtime.Sync;
using Agora.Storage;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationTreeTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqlitePendingMediaTests
{
    private static readonly string Pair = new('a', 64);

    private static SyncChat Export(SqliteConversationStore store, SyncChat tree) =>
        Assert.IsType<SyncChat>(store.ExportSyncRoot(Pair, tree.Root, null, true));

    private static SyncChat Pending(SyncChat tree) =>
        tree with { Blobs = tree.Blobs!.Select(b => b with { Path = "" }).ToArray() };

    [Fact]
    public void MissingImagesAreNotEmptyFilesAndAllReferencesHealAfterRestart()
    {
        var path = PrivatePath();
        var tree = Tree();
        var delayed = Pending(tree);
        using (var store = new SqliteConversationStore(path))
        {
            Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, delayed));
            Assert.True(store.ApplySync(Pair, delayed, true));
            Assert.False(store.ApplySync(Pair, delayed, true));
            Assert.Null(store.ExportSyncRoot(Pair, tree.Root));
            var graph = store.ReadSnapshot(Assert.Single(store.FullSync(Pair)).Key)!;
            string placeholder = graph.Messages.Single(m => m.ParentId == null)
                .Payload.Element.GetProperty("images")[0].GetString()!;
            Assert.StartsWith(Path.Combine(Path.GetDirectoryName(path)!, "media", "sync"), placeholder);
            Assert.False(File.Exists(placeholder));
        }
        using var reopened = new SqliteConversationStore(path);
        var waiting = Export(reopened, tree);
        Assert.Equal(delayed.Blobs!, waiting.Blobs!);
        Assert.Equal(tree.Messages, waiting.Messages);
        Assert.True(reopened.ApplySync(Pair, tree, true));
        Assert.False(reopened.ApplySync(Pair, delayed, true));
        Assert.False(reopened.ApplySync(Pair, tree, true));
        var full = reopened.ExportSyncRoot(Pair, tree.Root)!;
        Assert.Equal(tree.Messages, full.Messages);
        var local = Assert.Single(full.Blobs!).Path;
        Assert.NotEqual(tree.Blobs![0].Path, local);
        Assert.Equal(File.ReadAllBytes(tree.Blobs[0].Path), File.ReadAllBytes(local));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(local)!));
        var snapshot = reopened.ReadSnapshot(Assert.Single(reopened.FullSync(Pair)).Key)!;
        Assert.Equal(local, snapshot.Messages.Single(m => m.Id.StartsWith("tool_", StringComparison.Ordinal))
            .Payload.Element.GetProperty("segments")[0].GetProperty("toolImages")[0].GetProperty("path").GetString());
        Assert.True(reopened.DeleteConversation(snapshot.Conversation));
        Assert.False(File.Exists(local));
        using var raw = Open(path);
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sync_media";
        Assert.Equal(0L, cmd.ExecuteScalar());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostOrReplacedPublishedFilesCannotBlockNewHistoryOrLeakReplacement(bool oldSchema)
    {
        var path = PrivatePath();
        var tree = Tree();
        string local;
        using (var store = new SqliteConversationStore(path))
        {
            Assert.True(store.ApplySync(Pair, tree));
            local = Assert.Single(Export(store, tree).Blobs!).Path;
        }
        if (oldSchema)
        {
            using var raw = Open(path);
            Sql(raw, RemoveMediaSchema + "PRAGMA user_version=7");
            File.Delete(local);
        }
        else File.WriteAllText(local, "private unrelated bytes");
        using var reopened = new SqliteConversationStore(path);
        var delayed = Export(reopened, tree);
        var expected = Assert.Single(tree.Blobs!);
        Assert.Equal(expected with { Path = "", Size = oldSchema ? -1 : expected.Size }, Assert.Single(delayed.Blobs!));
        Assert.Equal(tree.Messages, delayed.Messages);
        var next = delayed with
        {
            Runs = [.. tree.Runs, new(new string('c', 64), null, 2, 12, 13)],
            Messages = [.. tree.Messages, new(new string('d', 64), null, new string('c', 64), 0, 0, 4, 12, "later", null)]
        };
        Assert.True(reopened.ApplySync(Pair, next, true));
        Assert.Equal(next.Messages, Export(reopened, tree).Messages);
        Assert.True(reopened.ApplySync(Pair, tree, true));
        var ready = Export(reopened, tree);
        Assert.Equal(next.Messages, ready.Messages);
        Assert.Equal(expected.Hash, Assert.Single(ready.Blobs!).Hash);
        Assert.NotEqual(local, Assert.Single(ready.Blobs!).Path);
        if (!oldSchema) Assert.Equal("private unrelated bytes", File.ReadAllText(local));
    }

    [Fact]
    public void AnEditedRunCannotPublishNewBytesFromAnOldPath()
    {
        var path = PrivatePath();
        using var store = new SqliteConversationStore(path);
        var tree = Tree();
        Assert.True(store.ApplySync(Pair, tree, true));
        var original = Assert.Single(Export(store, tree).Blobs!);
        File.WriteAllText(original.Path, "an unrelated file");
        using (var raw = Open(path))
            Sql(raw, """
                UPDATE messages SET payload=json_set(payload,'$.text','Edited')
                WHERE json_extract(payload,'$.text')='Generate'
                """);
        var revised = Export(store, tree);
        Assert.Contains(revised.Messages, row => row.Text == "Edited");
        Assert.Equal(original with { Path = "" }, Assert.Single(revised.Blobs!));
        Assert.Equal(revised.Messages, Export(store, tree).Messages);
    }

    [Fact]
    public void PartialCompletionsNeverUndoBytesAndAnInvalidBatchRollsBack()
    {
        var tree = Tree();
        var first = Assert.Single(tree.Blobs!);
        var another = DatabasePath();
        byte[] bytes = [1, 2, 3];
        File.WriteAllBytes(another, bytes);
        var second = new SyncBlob(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, another);
        tree = tree with
        {
            Messages = tree.Messages.Select(m => m.Text == "Done" ? m with
                { Detail = JsonSerializer.Serialize(new { images = new[] { "agora-media:" + second.Hash } }) } : m).ToArray(),
            Blobs = [first, second]
        };
        var path = PrivatePath();
        using var store = new SqliteConversationStore(path);
        var waiting = Pending(tree);
        Assert.True(store.ApplySync(Pair, waiting, true));
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair,
            tree with { Blobs = [first, second with { Path = first.Path }] }, true));
        Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!, "media", "sync")));
        Assert.All(Export(store, tree).Blobs!, file => Assert.Empty(file.Path));
        Assert.True(store.ApplySync(Pair, tree with { Blobs = [first, waiting.Blobs![1]] }, true));
        var saved = Export(store, tree).Blobs!.Single(b => b.Hash == first.Hash).Path;
        Assert.True(File.Exists(saved));
        Assert.True(store.ApplySync(Pair, tree with { Blobs = [waiting.Blobs![0], second] }, true));
        var healed = Export(store, tree);
        Assert.All(healed.Blobs!, file => Assert.True(File.Exists(file.Path)));
        Assert.Equal(saved, healed.Blobs!.Single(b => b.Hash == first.Hash).Path);
        Assert.Equal(tree.Messages, healed.Messages);
    }
}
