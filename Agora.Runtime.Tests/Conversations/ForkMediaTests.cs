using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ForkMediaTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ForkClonesDeclaredMediaAndPreservesDuplicatesAndUnavailableItems()
    {
        var paths = DesktopRuntimeTests.Paths();
        string media = Path.Combine(paths.Root, "media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media, "original.png"), foreign = Path.Combine(paths.Root, "outside.png");
        await File.WriteAllTextAsync(image, "owned image bytes", Token); await File.WriteAllTextAsync(foreign, "outside bytes", Token);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        var metadata = JsonSerializer.Serialize(new { items = new object[] {
            new { type = "image", file_name = "original.png", image_index = 0 },
            new { type = "image", file_name = "duplicate.png", image_index = 1 },
            new { type = "image", file_name = "outside.png", image_index = 2 },
            new { type = "file", file_name = "note.txt", text_content = "retained text" } } });
        SetPayload(paths.Database, "u", new { text = "question", images = new[] { image, image, foreign }, attachmentMeta = metadata });
        SetPayload(paths.Database, "m", new { text = "answer", segments = new object[] {
            new { type = "tool", toolImages = new[] { new { path = image } } } }, toolCallJson = JsonSerializer.Serialize(new[] {
                new { type = "tool", toolImages = new[] { new { path = image } } } }) });
        await using var runtime = new DesktopRuntime(paths);
        var original = runtime.Store.ReadSnapshot("c")!;
        var fork = await runtime.ForkConversationAsync("c", token: Token);
        var graph = runtime.Store.ReadSnapshot(fork.Id)!;
        var user = graph.Messages.Single(row => row.Role == StoredMessageRole.User).Payload.Element;
        var images = user.GetProperty("images").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(2, images.Length); Assert.Equal(images[0], images[1]); Assert.NotEqual(image, images[0]);
        Assert.Equal("owned image bytes", await File.ReadAllTextAsync(images[0], Token));
        using var meta = JsonDocument.Parse(user.GetProperty("attachmentMeta").GetString()!);
        var items = meta.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(4, items.Length); Assert.True(items[2].GetProperty("unavailable").GetBoolean());
        Assert.Equal("retained text", items[3].GetProperty("text_content").GetString());
        var model = graph.Messages.Single(row => row.Role == StoredMessageRole.Model).Payload.Element;
        Assert.Equal(images[0], model.GetProperty("segments")[0].GetProperty("toolImages")[0].GetProperty("path").GetString());
        Assert.DoesNotContain(image, model.GetProperty("toolCallJson").GetString());
        Assert.Equal(original.Messages, runtime.Store.ReadSnapshot("c")!.Messages);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(images[0])!));
        await File.WriteAllTextAsync(image, "changed source", Token);
        Assert.Equal("owned image bytes", await File.ReadAllTextAsync(images[0], Token));
        Assert.Equal("outside bytes", await File.ReadAllTextAsync(foreign, Token));
    }

    [Fact]
    public async Task FailedForkTransactionRemovesOnlyUnpublishedCopies()
    {
        var paths = DesktopRuntimeTests.Paths(); string media = Path.Combine(paths.Root, "media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media, "original.png"); await File.WriteAllTextAsync(image, "preserved", Token);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        SetPayload(paths.Database, "u", new { text = "question", images = new[] { image } });
        await using var runtime = new DesktopRuntime(paths);
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER fork_fail BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected fork failure'); END");
        await Assert.ThrowsAsync<SqliteException>(() => runtime.ForkConversationAsync("c", token: Token));
        Assert.Single(runtime.Store.ReadConversations()); Assert.Equal(2, runtime.Store.ReadSnapshot("c")!.Messages.Count);
        Assert.Empty(Directory.EnumerateDirectories(media, "fork-*"));
        Assert.Equal("preserved", await File.ReadAllTextAsync(image, Token));
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fork_fail");
        var fork = await runtime.ForkConversationAsync("c", token: Token);
        Assert.NotNull(runtime.Store.ReadSnapshot(fork.Id)); Assert.Single(Directory.EnumerateDirectories(media, "fork-*"));
    }

    [Fact]
    public async Task MalformedAttachmentMetadataRollsBackFilesAlreadyCopied()
    {
        var paths = DesktopRuntimeTests.Paths(); string media = Path.Combine(paths.Root,"media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media,"first.png"); await File.WriteAllTextAsync(image,"preserved",Token);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        SetPayload(paths.Database,"u",new { text = "question", images = new[] { image } });
        SetPayload(paths.Database,"m",new { text = "answer", attachmentMeta = "not json" });
        await using var runtime = new DesktopRuntime(paths);
        await Assert.ThrowsAnyAsync<JsonException>(() => runtime.ForkConversationAsync("c",token:Token));
        Assert.Single(runtime.Store.ReadConversations()); Assert.Empty(Directory.EnumerateDirectories(media,"fork-*"));
        Assert.Equal("preserved",await File.ReadAllTextAsync(image,Token));
    }

    private static void SetPayload(string database, string id, object payload)
    {
        using var raw = SqliteStorageSchemaTests.Open(database); using var command = raw.CreateCommand();
        command.CommandText = "UPDATE messages SET payload=$p WHERE id=$id";
        command.Parameters.AddWithValue("$p",JsonSerializer.Serialize(payload)); command.Parameters.AddWithValue("$id",id); command.ExecuteNonQuery();
    }
}
