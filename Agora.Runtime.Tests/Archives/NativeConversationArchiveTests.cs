using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class NativeConversationArchiveTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ExportHasVersion6EnvelopeAndRoundTripsGraphSelectionsAndUnknownFields()
    {
        var path = SqliteStorageSchemaTests.DatabasePath();
        using var source = Seed(path);
        var before = source.ReadSnapshot("c")!;
        string archivePath = path + ".agora", workspace = Workspace(path);
        var exported = NativeConversationArchive.Export(source, archivePath, workspace, Token);
        Assert.Equal(1, exported.Conversations);
        using var archive = new NativeArchive(archivePath, Token);
        Assert.Equal(6, archive.Version);
        Assert.Equal(new[] { "conversations" }, archive.Categories);
        Assert.Contains("conv/index.json", archive.Names);
        Assert.Contains("conv/tasks.json", archive.Names);
        Assert.False(archive.ReadObject("manifest.json").GetProperty("has_api_keys").GetBoolean());
        Assert.Equal(2, archive.GraphRecords(Token).Count(row => row.Array == "messages"));
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(target, archive, false, workspace, Token);
        var after = target.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.Select(row => row.Id), after.Messages.Select(row => row.Id));
        Assert.Equal(before.MessageSelections, after.MessageSelections);
        Assert.Equal(before.RunSelections, after.RunSelections);
        Assert.Equal("kept", after.Conversation.Payload.Element.GetProperty("draft").GetString());
        Assert.Equal("opaque", after.Messages[1].Payload.Element.GetProperty("signature").GetString());
        Assert.Equal("{\"type\":\"loop\"}", after.Messages[0].Payload.Element.GetProperty("sourceJson").GetString());
        Assert.Empty(Directory.EnumerateFiles(workspace));
        Assert.Equal(before.Conversation, source.ReadSnapshot("c")!.Conversation);
    }

    [Fact]
    public void ImportTerminalizesActiveRunsAndPreservesLastCheckpoint()
    {
        var path = SqliteStorageSchemaTests.DatabasePath(); using var source = Seed(path, live: true);
        string archivePath = path + ".agora"; NativeConversationArchive.Export(source, archivePath, Workspace(path), Token);
        using var archive = new NativeArchive(archivePath, Token);
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(target, archive, false, Workspace(path), Token);
        var graph = target.ReadSnapshot("c")!;
        Assert.Equal(RunStatus.Stopped, graph.Runs.Single().Status);
        Assert.Equal(RunEndReason.ProcessRecovered, graph.Runs.Single().EndReason);
        Assert.Equal(StoredMessageStatus.Stopped, graph.Messages[1].Status);
        Assert.Equal("partial answer", graph.Messages[1].Payload.Element.GetProperty("text").GetString());
        Assert.True(source.ReadSnapshot("c")!.Runs.Single().IsLive);
    }

    [Fact]
    public void MergeKeepsExistingIdentityAndReplaceIsAtomicOnTriggerFailure()
    {
        var path = SqliteStorageSchemaTests.DatabasePath(); using var source = Seed(path);
        string archivePath = path + ".agora"; NativeConversationArchive.Export(source, archivePath, Workspace(path), Token);
        using var archive = new NativeArchive(archivePath, Token);
        string targetPath = SqliteStorageSchemaTests.DatabasePath(); using var target = Seed(targetPath);
        using (var raw = SqliteStorageSchemaTests.Open(targetPath))
            SqliteStorageSchemaTests.Sql(raw, "UPDATE conversations SET title='local title'");
        NativeConversationArchive.Import(target, archive, false, Workspace(path), Token);
        Assert.Equal("local title", target.ReadSnapshot("c")!.Conversation.Title);
        using (var raw = SqliteStorageSchemaTests.Open(targetPath))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER archive_fail BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => NativeConversationArchive.Import(target, archive, true, Workspace(path), Token));
        Assert.Equal("local title", target.ReadSnapshot("c")!.Conversation.Title);
        Assert.Equal(2, target.ReadSnapshot("c")!.Messages.Count);
        using (var raw = SqliteStorageSchemaTests.Open(targetPath)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER archive_fail");
        NativeConversationArchive.Import(target, archive, true, Workspace(path), Token);
        Assert.Equal("title", target.ReadSnapshot("c")!.Conversation.Title);
    }

    [Fact]
    public void InvalidGraphAndCancellationNeverDeleteExistingDataOrPublishPartialExport()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(); using var target = Seed(path);
        string archivePath = path + ".agora";
        CreateArchive(archivePath, 6, new Dictionary<string,string> {
            ["conv/index.json"] = "{\"conversations\":[{\"id\":\"bad\",\"entry\":\"conv/items/626164.json\"}]}",
            ["conv/items/626164.json"] = "{\"conversations\":[{\"id\":\"bad\"}],\"runs\":[],\"messages\":[{\"id\":\"m\",\"conversationId\":\"bad\",\"runId\":\"missing\",\"timestamp\":1}],\"loops\":[]}",
            ["conv/tasks.json"] = "{\"tasks\":[]}" });
        using var archive = new NativeArchive(archivePath, Token);
        Assert.Throws<InvalidDataException>(() => NativeConversationArchive.Import(target, archive, true, Workspace(path), Token));
        Assert.Equal(2, target.ReadSnapshot("c")!.Messages.Count);
        string destination = path + ".existing"; File.WriteAllText(destination, "existing backup");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => NativeConversationArchive.Export(target, destination, Workspace(path), cancelled.Token));
        Assert.Equal("existing backup", File.ReadAllText(destination));
        Assert.Empty(Directory.EnumerateFiles(Workspace(path)));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("C:/drive")]
    [InlineData("dir\\ambiguous")]
    [InlineData("dir//empty")]
    public void UnsafeArchivePathsFailBeforeRestoration(string name)
    {
        string path = SqliteStorageSchemaTests.DatabasePath() + ".agora";
        CreateArchive(path, 6, new Dictionary<string,string> { [name] = "{}" }, conversations: false);
        Assert.Throws<InvalidDataException>(() => new NativeArchive(path, Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void UnsupportedVersionFailsClosed(int version)
    {
        string path = SqliteStorageSchemaTests.DatabasePath() + ".agora";
        CreateArchive(path, version, new Dictionary<string,string>(), conversations: false);
        Assert.Throws<InvalidDataException>(() => new NativeArchive(path, Token));
    }

    [Fact]
    public void LegacyVersion4GraphUsesTheSameStagingAndVersion5RequiresTasks()
    {
        string path = SqliteStorageSchemaTests.DatabasePath(); using var source = Seed(path);
        using var data = new MemoryStream(); using (var writer = new Utf8JsonWriter(data)) source.WriteNativeConversation(writer, "c", Token);
        string legacy = path + ".v4"; CreateArchive(legacy, 4, new Dictionary<string,string> { ["conversations.json"] = Encoding.UTF8.GetString(data.ToArray()) });
        using var archive = new NativeArchive(legacy, Token);
        using var target = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
        NativeConversationArchive.Import(target, archive, false, Workspace(path), Token);
        Assert.Equal(2, target.ReadSnapshot("c")!.Messages.Count);
        string invalid = path + ".v5"; CreateArchive(invalid, 5, new Dictionary<string,string> { ["conv/index.json"] = "{\"conversations\":[]}" });
        Assert.Throws<InvalidDataException>(() => new NativeArchive(invalid, Token));
    }

    private static string Workspace(string path) => path + ".workspace";
    internal static SqliteConversationStore Seed(string path, bool live = false)
    {
        var store = new SqliteConversationStore(path);
        using var raw = SqliteStorageSchemaTests.Open(path);
        SqliteStorageSchemaTests.Sql(raw, "INSERT INTO conversations VALUES('c','title','model',1,2,0,'{\"draft\":\"kept\",\"isPinned\":true}')");
        SqliteStorageSchemaTests.Sql(raw, live ? "INSERT INTO runs VALUES('r','c',NULL,0,0,1,2,NULL,NULL,NULL,1,'{}')" : "INSERT INTO runs VALUES('r','c',NULL,2,0,1,2,NULL,2,0,NULL,'{}')");
        SqliteStorageSchemaTests.Sql(raw, "INSERT INTO messages VALUES('u','c',NULL,'r',0,NULL,0,4,1,NULL,'{\"text\":\"question\",\"sourceJson\":\"{\\\"type\\\":\\\"loop\\\"}\"}')");
        SqliteStorageSchemaTests.Sql(raw, "INSERT INTO messages VALUES('m','c','u','r',1,NULL,1," + (live ? "1" : "4") + ",2,'model','{\"text\":\"partial answer\",\"signature\":\"opaque\"}')");
        SqliteStorageSchemaTests.Sql(raw, "INSERT INTO message_selections VALUES('c',NULL,'u'); INSERT INTO message_selections VALUES('c','u','m'); INSERT INTO run_selections VALUES('c',NULL,'r')");
        return store;
    }

    internal static void CreateArchive(string path, int version, IReadOnlyDictionary<string,string> entries, bool conversations = true)
    {
        using var file = File.Create(path); using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var all = new Dictionary<string,string>(entries) { ["manifest.json"] = JsonSerializer.Serialize(new { agora_export_version = version, categories = conversations ? new[] { "conversations" } : Array.Empty<string>() }) };
        foreach (var (name, content) in all) { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(content); }
    }
}
