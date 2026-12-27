using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class IncrementalArchiveTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void UnchangedCompressedEntriesAndMediaAreCopiedWhileChangedNewAndDeletedGraphsAreCurrent()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(), work = path + ".work", media = path + ".media";
        Directory.CreateDirectory(media);
        string image = Path.Combine(media, "owned.png"); byte[] bytes = Enumerable.Range(0, 8192).Select(i => (byte)(i * 17)).ToArray();
        File.WriteAllBytes(image, bytes);
        using var store = NativeConversationArchiveTests.Seed(path);
        using (var sql = SqliteStorageSchemaTests.Open(path))
        {
            SqliteStorageSchemaTests.Sql(sql, "INSERT INTO conversations VALUES('d','old',NULL,1,2,0,'{}'); INSERT INTO conversations VALUES('gone','gone',NULL,1,2,0,'{}')");
            using var command = sql.CreateCommand(); command.CommandText = "UPDATE messages SET payload=$payload WHERE id='u'";
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new { text = "question", images = new[] { image } })); command.ExecuteNonQuery();
        }
        string baseline = path + ".base.agora", output = path + ".next.agora";
        NativeConversationArchive.Export(store, baseline, work, Token, mediaRoot: media);
        string resource;
        using (var zip = new NativeArchive(baseline, Token)) resource = zip.Names.Single(name => name.StartsWith("media/"));
        byte[] original = File.ReadAllBytes(baseline);
        File.Delete(image);
        using (var sql = SqliteStorageSchemaTests.Open(path))
            SqliteStorageSchemaTests.Sql(sql, "UPDATE conversations SET title='changed',data_changed_at=40 WHERE id='d'; DELETE FROM conversations WHERE id='gone'; INSERT INTO conversations VALUES('new','new',NULL,3,4,0,'{}')");
        var result = NativeConversationArchive.Export(store, output, work, Token, mediaRoot: media, baselinePath: baseline);
        Assert.Equal(1, result.ReusedConversations); Assert.Equal(3, result.Conversations); Assert.Empty(result.Warnings);
        Assert.Equal(original, File.ReadAllBytes(baseline));
        Assert.Equal(Compressed(baseline, NativeArchive.ConversationEntry("c")), Compressed(output, NativeArchive.ConversationEntry("c")));
        Assert.Equal(Compressed(baseline, resource), Compressed(output, resource));
        using var archive = new NativeArchive(output, Token);
        Assert.DoesNotContain(NativeArchive.ConversationEntry("gone"), archive.Names);
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(target, archive, false, work, Token, mediaRoot: Path.Combine(media, "restored"));
        Assert.Equal("changed", target.ReadSnapshot("d")!.Conversation.Title);
        Assert.NotNull(target.ReadSnapshot("new"));
        string restored = target.ReadSnapshot("c")!.Messages.Single(row => row.Id == "u").Payload.Element.GetProperty("images")[0].GetString()!;
        Assert.Equal(bytes, File.ReadAllBytes(restored)); Assert.Empty(Directory.EnumerateFiles(work));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("old")]
    [InlineData("missing-media")]
    [InlineData("wrong-watermark")]
    public void InvalidBaselineFallsBackToACompleteArchive(string kind)
    {
        string path = SqliteStorageSchemaTests.DatabasePath(), baseline = path + ".base", work = path + ".work";
        using var store = NativeConversationArchiveTests.Seed(path);
        if (kind == "corrupt") File.WriteAllText(baseline, "broken ZIP");
        else if (kind == "old") NativeConversationArchiveTests.CreateArchive(baseline, 4,
            new Dictionary<string, string> { ["conversations.json"] = "{}" });
        else if (kind != "missing")
        {
            NativeConversationArchive.Export(store, baseline, work, Token);
            using var zip = ZipFile.Open(baseline, ZipArchiveMode.Update);
            var entry = zip.GetEntry("conv/index.json")!; string json;
            using (var reader = new StreamReader(entry.Open())) json = reader.ReadToEnd();
            var document = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            var row = document["conversations"]![0]!;
            if (kind == "missing-media") row["mediaEntries"] = new System.Text.Json.Nodes.JsonArray("media/images/missing.png");
            else row["dataChangedAt"] = 999;
            entry.Delete(); using var writer = new StreamWriter(zip.CreateEntry("conv/index.json").Open()); writer.Write(document.ToJsonString());
        }
        string output = path + ".out.agora";
        var result = NativeConversationArchive.Export(store, output, work, Token, baselinePath: baseline);
        Assert.Equal(0, result.ReusedConversations); Assert.Contains(result.Warnings, value => value.Contains("complete archive", StringComparison.Ordinal));
        using var archive = new NativeArchive(output, Token); Assert.Equal(2, archive.GraphRecords(Token).Count(row => row.Array == "messages"));
        Assert.Empty(Directory.EnumerateFiles(work)); Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(output) + ".*.tmp*"));
    }

    [Fact]
    public void NewTasksAndPortableCategoriesReplaceOldOnesAndSamePathPublishIsAtomic()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(), work = path + ".work", archivePath = path + ".agora";
        using var store = NativeConversationArchiveTests.Seed(path);
        NativeConversationArchive.Export(store, archivePath, work, Token,
            portableEntries: new Dictionary<string, string> { ["memories/old.md"] = "old" });
        var result = NativeConversationArchive.Export(store, archivePath, work, Token,
            tasks: [JsonSerializer.SerializeToElement(new { id = "new-task" })],
            portableEntries: new Dictionary<string, string> { ["system_prompts.json"] = "[]" }, baselinePath: archivePath);
        Assert.Equal(1, result.ReusedConversations);
        using var archive = new NativeArchive(archivePath, Token);
        Assert.DoesNotContain("memories/old.md", archive.Names); Assert.Contains("system_prompts.json", archive.Names);
        Assert.Equal("new-task", Assert.Single(archive.TaskRecords(Token)).GetProperty("id").GetString());
    }

    [Fact]
    public void LoopChangesInvalidateReuseWithoutAConversationWatermarkChange()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(), work = path + ".work", baseline = path + ".base", output = path + ".next";
        using var store = NativeConversationArchiveTests.Seed(path);
        NativeConversationArchive.Export(store, baseline, work, Token, loops: [JsonSerializer.SerializeToElement(new { conversationId = "c", prompt = "old" })]);
        var changed = NativeConversationArchive.Export(store, output, work, Token,
            loops: [JsonSerializer.SerializeToElement(new { conversationId = "c", prompt = "new" })], baselinePath: baseline);
        Assert.Equal(0, changed.ReusedConversations);
        using (var archive = new NativeArchive(output, Token))
            Assert.Equal("new", Assert.Single(archive.GraphRecords(Token), row => row.Array == "loops").Value.GetProperty("prompt").GetString());
        var removed = NativeConversationArchive.Export(store, output, work, Token, loops: [], baselinePath: baseline);
        Assert.Equal(0, removed.ReusedConversations);
        using var empty = new NativeArchive(output, Token); Assert.DoesNotContain(empty.GraphRecords(Token), row => row.Array == "loops");
    }

    [Fact]
    public void CancellationAndPublicationFailurePreserveBaselineAndDestinationAndRemoveTemporaryFiles()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(), work = path + ".work", baseline = path + ".base", output = path + ".out";
        using var store = NativeConversationArchiveTests.Seed(path);
        NativeConversationArchive.Export(store, baseline, work, Token); byte[] original = File.ReadAllBytes(baseline);
        File.WriteAllText(output, "existing"); using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => NativeConversationArchive.Export(store, output, work, cancel.Token, baselinePath: baseline));
        Assert.Equal("existing", File.ReadAllText(output));
        string directory = path + ".directory"; Directory.CreateDirectory(directory);
        Assert.Throws(OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException), () => NativeConversationArchive.Export(store, directory, work, Token, baselinePath: baseline));
        Assert.Equal(original, File.ReadAllBytes(baseline)); Assert.Equal("existing", File.ReadAllText(output));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(directory) + ".*.tmp*"));
        Assert.Empty(Directory.EnumerateFiles(work)); Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(output) + ".*.tmp*"));
    }

    // Test fixtures are small non-Zip64 archives. Compare the compressed payload, not decompressed JSON.
    private static byte[] Compressed(string path, string name)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
        int end = bytes.Length - 22;
        while (end >= 0 && BitConverter.ToUInt32(bytes, end) != 0x06054b50) end--;
        Assert.True(end >= 0); reader.BaseStream.Position = end + 16;
        reader.BaseStream.Position = reader.ReadUInt32();
        while (reader.ReadUInt32() == 0x02014b50)
        {
            reader.BaseStream.Seek(16, SeekOrigin.Current); uint compressed = reader.ReadUInt32(); reader.ReadUInt32();
            ushort nameLength = reader.ReadUInt16(), extra = reader.ReadUInt16(), comment = reader.ReadUInt16();
            reader.BaseStream.Seek(8, SeekOrigin.Current); uint offset = reader.ReadUInt32();
            string entryName = Encoding.UTF8.GetString(reader.ReadBytes(nameLength)); reader.BaseStream.Seek(extra + comment, SeekOrigin.Current);
            if (entryName != name) continue;
            reader.BaseStream.Position = offset + 26; ushort localName = reader.ReadUInt16(), localExtra = reader.ReadUInt16();
            reader.BaseStream.Seek(localName + localExtra, SeekOrigin.Current); return reader.ReadBytes(checked((int)compressed));
        }
        throw new InvalidDataException("Compressed fixture entry not found.");
    }
}
