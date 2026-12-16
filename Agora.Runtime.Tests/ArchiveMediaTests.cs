using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ArchiveMediaTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ImagesVideoDraftAndToolThumbnailsRoundTripBytesAndShareOneCopiedResource()
    {
        string file = Archive(); using var archive = new NativeArchive(file, Token);
        string workspace = file + ".workspace", mediaRoot = file + ".media";
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        var result = NativeConversationArchive.Import(target, archive, false, workspace, Token, mediaRoot);
        Assert.Empty(result.Warnings);
        var graph = target.ReadSnapshot("c")!;
        var image = graph.Messages.Single(row => row.Id == "u").Payload.Element.GetProperty("images")[0].GetString()!;
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2, 3 }, File.ReadAllBytes(image));
        using var meta = JsonDocument.Parse(graph.Messages.Single(row => row.Id == "u").Payload.Element.GetProperty("attachmentMeta").GetString()!);
        Assert.False(meta.RootElement.GetProperty("items")[0].GetProperty("unavailable").GetBoolean());
        Assert.Null(meta.RootElement.GetProperty("items")[0].GetProperty("originalUri").GetString());
        string video = meta.RootElement.GetProperty("items")[1].GetProperty("originalUri").GetString()!;
        Assert.Equal("video bytes", File.ReadAllText(video));
        using var drafts = JsonDocument.Parse(graph.Conversation.Payload.Element.GetProperty("draftAttachments").GetString()!);
        Assert.Equal("draft bytes", File.ReadAllText(drafts.RootElement[0].GetProperty("localPath").GetString()!));
        var toolImage = graph.Messages.Single(row => row.Id == "m").Payload.Element.GetProperty("segments")[0].GetProperty("toolImages")[0].GetProperty("path").GetString();
        Assert.Equal(image, toolImage);
        Assert.Equal(3, Directory.EnumerateFiles(mediaRoot, "*", SearchOption.AllDirectories).Count());
        string exported = file + ".export";
        NativeConversationArchive.Export(target, exported, workspace, Token, mediaRoot: mediaRoot);
        using var roundtrip = new NativeArchive(exported, Token);
        Assert.Equal(3, roundtrip.Names.Count(name => name.StartsWith("media/", StringComparison.Ordinal)));
        string serialized = string.Join("\n", roundtrip.GraphRecords(Token).Select(record => record.Value.GetRawText()));
        Assert.DoesNotContain(mediaRoot.Replace("\\", "\\\\"), serialized);
        Assert.DoesNotContain("content://foreign-device", serialized);
        string exportedImage = roundtrip.GraphRecords(Token).Single(record => record.Array == "messages" && record.Value.GetProperty("id").GetString() == "u").Value.GetProperty("images")[0].GetString()!;
        using var stream = roundtrip.Open(exportedImage); using var bytes = new MemoryStream(); stream.CopyTo(bytes);
        Assert.Equal(File.ReadAllBytes(image), bytes.ToArray());
        Assert.Equal(3, roundtrip.ReadObject("conv/index.json").GetProperty("conversations")[0].GetProperty("mediaEntries").GetArrayLength());
    }

    [Fact]
    public void MissingImagesBecomeOrderedNamedPlaceholdersAndForeignPathsAreNeverOpened()
    {
        string file = Archive(missing: true); using var archive = new NativeArchive(file, Token);
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        var result = NativeConversationArchive.Import(target, archive, false, file + ".workspace", Token, file + ".media");
        Assert.Contains(result.Warnings, warning => warning.Contains("placeholders", StringComparison.Ordinal));
        var payload = target.ReadSnapshot("c")!.Messages.Single(row => row.Id == "u").Payload.Element;
        Assert.Empty(payload.GetProperty("images").EnumerateArray());
        using var meta = JsonDocument.Parse(payload.GetProperty("attachmentMeta").GetString()!);
        var first = meta.RootElement.GetProperty("items")[0];
        Assert.Equal("photo.png", first.GetProperty("file_name").GetString());
        Assert.True(first.GetProperty("unavailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("image_index").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("originalUri").ValueKind);
    }

    [Fact]
    public void TargetRollbackDeletesOnlyNewMediaAndRetainsExistingGraph()
    {
        string file = Archive(); using var archive = new NativeArchive(file, Token);
        string database = SqliteStorageSchemaTests.DatabasePath(), mediaRoot = file + ".media";
        using var target = NativeConversationArchiveTests.Seed(database);
        using (var raw = SqliteStorageSchemaTests.Open(database))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER reject_media_graph BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected'); END");
        Directory.CreateDirectory(mediaRoot); string existing = Path.Combine(mediaRoot, "existing.bin"); File.WriteAllText(existing, "existing");
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => NativeConversationArchive.Import(target, archive, true, file + ".workspace", Token, mediaRoot));
        Assert.Equal(new[] { existing }, Directory.EnumerateFiles(mediaRoot, "*", SearchOption.AllDirectories));
        Assert.Equal("existing", File.ReadAllText(existing));
        Assert.Equal("title", target.ReadSnapshot("c")!.Conversation.Title);
    }

    private static string Archive(bool missing = false)
    {
        string file = SqliteStorageSchemaTests.DatabasePath() + ".agora";
        string image = missing ? "C:/foreign-device/not-opened.png" : "media/images/photo.png";
        var meta = new JsonObject { ["items"] = new JsonArray(
            new JsonObject { ["type"] = "image", ["image_index"] = 0, ["file_name"] = "photo.png", ["originalUri"] = "content://foreign-device/photo" },
            new JsonObject { ["type"] = "video", ["originalUri"] = "media/videos/movie.mp4", ["file_name"] = "movie.mp4" }) };
        var drafts = new JsonArray(new JsonObject { ["uri"] = "media/drafts/note.txt", ["localPath"] = "media/drafts/note.txt", ["type"] = "file", ["fileName"] = "note.txt" });
        var segments = new JsonArray(new JsonObject { ["type"] = "answer", ["content"] = "answer", ["toolImages"] = new JsonArray(new JsonObject { ["path"] = "media/images/photo.png" }) });
        var document = new JsonObject
        {
            ["conversations"] = new JsonArray(new JsonObject { ["id"] = "c", ["title"] = "media", ["draftAttachments"] = drafts.ToJsonString() }),
            ["runs"] = new JsonArray(new JsonObject { ["id"] = "r", ["conversationId"] = "c", ["startedAt"] = 1, ["lastCheckpointAt"] = 2 }),
            ["messages"] = new JsonArray(
                new JsonObject { ["id"] = "u", ["conversationId"] = "c", ["runId"] = "r", ["runSequence"] = 0, ["participant"] = "USER", ["timestamp"] = 1,
                    ["text"] = "question", ["images"] = new JsonArray(image), ["attachmentMeta"] = meta.ToJsonString() },
                new JsonObject { ["id"] = "m", ["parentId"] = "u", ["conversationId"] = "c", ["runId"] = "r", ["runSequence"] = 1, ["timestamp"] = 2,
                    ["text"] = "answer", ["toolCallJson"] = segments.ToJsonString() }), ["loops"] = new JsonArray()
        };
        NativeConversationArchiveTests.CreateArchive(file, 6, new Dictionary<string,string>
        {
            ["conv/index.json"] = "{\"conversations\":[{\"id\":\"c\",\"entry\":\"conv/items/63.json\"}]}",
            ["conv/items/63.json"] = document.ToJsonString(), ["conv/tasks.json"] = "{\"tasks\":[]}",
            ["media/videos/movie.mp4"] = "video bytes", ["media/drafts/note.txt"] = "draft bytes"
        });
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        { using var stream = zip.CreateEntry("media/images/photo.png").Open(); stream.Write(new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2, 3 }); }
        return file;
    }
}
