using Agora.Execution;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ArchiveAtomicityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AutomationFailureRollsBackReplacementGraphAndSurvivesRestart()
    {
        var sourcePaths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(sourcePaths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(sourcePaths.Database)) { }
        var now = DateTimeOffset.UtcNow;
        string file = Path.Combine(sourcePaths.Root, "atomic.agora");
        await using (var source = new DesktopRuntime(sourcePaths))
        {
            source.Automation.SaveTask(TaskDefinition("imported"), now);
            await source.ExportConversationsAsync(file, Token);
        }
        using var archive = new NativeArchive(file, Token);
        var targetPaths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(targetPaths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(targetPaths.Database)) { }
        await using (var target = new DesktopRuntime(targetPaths))
        {
            target.Automation.SaveTask(TaskDefinition("local"), now);
            using (var raw = SqliteStorageSchemaTests.Open(targetPaths.Database))
                SqliteStorageSchemaTests.Sql(raw, "UPDATE conversations SET title='local title'; CREATE TRIGGER fail_automation BEFORE UPDATE ON automation_state BEGIN SELECT RAISE(ABORT,'injected automation failure'); END");
            await Assert.ThrowsAsync<SqliteException>(() => target.ImportConversationsAsync(archive, true, Token));
            Assert.Equal("local title", target.Store.ReadSnapshot("c")!.Conversation.Title);
            Assert.Equal(2, target.Store.ReadSnapshot("c")!.Messages.Count);
            Assert.Equal("local", Assert.Single(target.Automation.Tasks).Id);
            var observer = new AutomationStore(targetPaths.Root, target.Store);
            Assert.Equal("local", Assert.Single(observer.Tasks).Id);
            using (var raw = SqliteStorageSchemaTests.Open(targetPaths.Database))
                SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER fail_automation");
        }
        await using (var reopened = new DesktopRuntime(targetPaths))
        {
            Assert.Equal("local title", reopened.Store.ReadSnapshot("c")!.Conversation.Title);
            Assert.Equal("local", Assert.Single(reopened.Automation.Tasks).Id);
            await reopened.ImportConversationsAsync(archive, true, Token);
            Assert.Equal("title", reopened.Store.ReadSnapshot("c")!.Conversation.Title);
            Assert.Equal("imported", Assert.Single(reopened.Automation.Tasks).Id);
            Assert.False(reopened.Automation.Tasks[0].Enabled);
        }
        await using var committed = new DesktopRuntime(targetPaths);
        Assert.Equal("imported", Assert.Single(committed.Automation.Tasks).Id);
        Assert.Equal("title", committed.Store.ReadSnapshot("c")!.Conversation.Title);
    }

    [Fact]
    public void LegacyDocumentMigratesOnceWithoutBeingDeletedOrOverridingDatabase()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        var legacy = new AutomationStore(paths.Root);
        legacy.SaveTask(TaskDefinition("legacy"), DateTimeOffset.UtcNow);
        string file = Path.Combine(paths.Root, "automation.json");
        var original = File.ReadAllBytes(file);
        using (var graph = new SqliteConversationStore(paths.Database))
        {
            var migrated = new AutomationStore(paths.Root, graph);
            Assert.Equal("legacy", Assert.Single(migrated.Tasks).Id);
            migrated.SaveTask(TaskDefinition("new"), DateTimeOffset.UtcNow);
            Assert.Equal(original, File.ReadAllBytes(file));
            legacy.SaveTask(TaskDefinition("stale"), DateTimeOffset.UtcNow);
        }
        using var reopened = new SqliteConversationStore(paths.Database);
        var durable = new AutomationStore(paths.Root, reopened);
        Assert.Equal(new[] { "legacy", "new" }, durable.Tasks.Select(task => task.Id));
        var other = new AutomationStore(paths.Root, reopened);
        durable.SaveTask(TaskDefinition("latest"), DateTimeOffset.UtcNow);
        Assert.Contains(other.Tasks, task => task.Id == "latest");
        Assert.DoesNotContain(other.Tasks, task => task.Id == "stale");
    }

    private static ScheduledAgentTask TaskDefinition(string id) =>
        new(id, id, "question", "", null, "model", "", TimeZoneInfo.Utc.Id);
}
