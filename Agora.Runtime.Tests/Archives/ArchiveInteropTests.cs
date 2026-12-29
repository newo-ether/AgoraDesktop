using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ArchiveInteropTests
{
    [Fact]
    public void ExchangeConversationGraphs()
    {
        var token = TestContext.Current.CancellationToken;
        var lab = Environment.GetEnvironmentVariable("AGORA_ARCHIVE_LAB_DIR");
        var database = SqliteStorageSchemaTests.DatabasePath();
        var work = database + ".work";
        var folder = lab ?? Directory.CreateDirectory(database + ".fixtures").FullName;
        string FileName(string name) => Path.Combine(folder, name + ".agora");
        void Export(SqliteConversationStore store, string name)
        {
            Assert.False(File.Exists(FileName(name)));
            NativeConversationArchive.Export(store, FileName(name), work, token);
        }
        void Read(string name, string answer, string? output = null)
        {
            using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath());
            using var archive = new NativeArchive(FileName(name), token);
            NativeConversationArchive.Import(store, archive, false, work, token);
            var graph = store.ReadSnapshot("c")!;
            var path = DesktopRuntime.SelectedMessages(graph);
            Assert.Equal(["u", "m"], path.Select(row => row.Id));
            Assert.Equal(["question", answer], path.Select(row => row.Payload.Element.GetProperty("text").GetString()));
            Assert.False(Assert.Single(graph.Runs).IsLive);
            if (output != null) Export(store, output);
        }
        if (lab == null || !File.Exists(FileName("android")))
        {
            using var source = NativeConversationArchiveTests.Seed(database);
            Export(source, "desktop");
            NativeConversationArchiveTests.CreateArchive(FileName("legacy"), 4, new Dictionary<string, string>
            {
                ["conversations.json"] = """
                    {"conversations":[{"id":"c","title":"legacy","lastUpdated":2,"selectedBranchesJson":"{\"null\":\"u\",\"u\":\"m\"}"}],
                     "runs":[],"loops":[],"tasks":[],"messages":[
                     {"id":"u","conversationId":"c","text":"question","participant":"USER","status":"SUCCESS","timestamp":1},
                     {"id":"m","conversationId":"c","parentId":"u","text":"legacy","participant":"MODEL","status":"SUCCESS","timestamp":2}]}
                    """
            });
            Read("desktop", "partial answer");
            Read("legacy", "legacy");
        }
        else
        {
            Read("android", "Android ✓", "desktop-return");
            Read("android-return", "partial answer");
            Read("android-legacy", "legacy");
        }
    }
}
