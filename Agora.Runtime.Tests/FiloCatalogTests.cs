using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloCatalogTests
{
    [Fact]
    public void PlaceholderTitlesExactlyMatchTheDesktopCatalog()
    {
        using var asset = typeof(FiloCatalogTests).Assembly.GetManifestResourceStream("desktop-strings.json")!;
        using var document = JsonDocument.Parse(asset);
        var labels = document.RootElement.GetProperty("New Chat").EnumerateObject()
            .Select(item => item.Value.GetString()!).Append("New Chat").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(labels.Order(StringComparer.Ordinal), FiloSession.NewChatTitles.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ListReadsTurnHeadsFromTheHeaderSnapshotAndPreservesDirectDraftStatus()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var writer = SqliteStorageSchemaTests.Open(runtime.Paths.Database);
        SqliteStorageSchemaTests.Sql(writer, """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload) VALUES
                ('a','Named',3,3,1,'{}'), ('draft','New Chat',2,2,0,'{}'), ('task','Private',4,4,0,'{"taskId":"t"}');
            INSERT INTO runs VALUES('prior-a','a',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO runs VALUES('prior-b','a',NULL,2,0,1,1,NULL,2,0,NULL,'{}');
            INSERT INTO runs VALUES('active','a',NULL,0,1,2,3,NULL,NULL,NULL,1,'{}');
            INSERT INTO messages VALUES('u','a',NULL,'prior-a',0,NULL,0,4,1,NULL,'{"text":"question"}');
            """);

        // The title comparison runs after SQLite has yielded the header.
        // Commit through a second WAL connection before the turn-head query.
        var titles = new HashSet<string>(new DuringTitleCheck(() => SqliteStorageSchemaTests.Sql(writer, """
            BEGIN;
            UPDATE conversations SET title='Updated',unread=0,last_updated=4,data_changed_at=4 WHERE id='a';
            UPDATE runs SET active_slot=NULL,status=2,ended_at=4,end_reason=0 WHERE id='active';
            COMMIT;
            """))) { "New Chat" };
        var old = Assert.Single(runtime.ReadRemoteSessions(token, new(51, null, titles)));
        Assert.Equal("Named", old.Conversation.Title);
        Assert.True(old.Conversation.HasUnreadGeneration);
        Assert.Equal("active", old.Active);
        Assert.Equal("prior-b", old.Completed);
        var fresh = Assert.Single(runtime.ReadRemoteSessions(token, new(51, null, FiloSession.NewChatTitles)));
        Assert.Equal("Updated", fresh.Conversation.Title);
        Assert.False(fresh.Conversation.HasUnreadGeneration);
        Assert.Null(fresh.Active);
        Assert.Equal("active", fresh.Completed);

        using var session = new FiloSession(runtime);
        var response = JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "statuses", ids = new[] { "draft", "task", "a", "missing" } }),
            token), JsonSerializerOptions.Web);
        var statuses = response.GetProperty("statuses");
        Assert.Equal(["a", "draft"], statuses.EnumerateArray().Select(row => row.GetProperty("id").GetString()));
        Assert.Equal("active", statuses[0].GetProperty("completedTurnId").GetString());
        Assert.Equal("idle", statuses[1].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, statuses[1].GetProperty("activeTurnId").ValueKind);
    }

    [Fact]
    public async Task CancellationAfterReadingAHeaderReleasesTheSnapshot()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var writer = SqliteStorageSchemaTests.Open(runtime.Paths.Database);
        SqliteStorageSchemaTests.Sql(writer, """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload) VALUES ('a','Named',3,3,1,'{}');
            INSERT INTO runs VALUES('active','a',NULL,0,1,2,3,NULL,NULL,NULL,1,'{}');
            """);
        using var cancel = new CancellationTokenSource();
        var titles = new HashSet<string>(new DuringTitleCheck(cancel.Cancel)) { "New Chat" };
        Assert.Throws<OperationCanceledException>(() => runtime.ReadRemoteSessions(cancel.Token, new(51, null, titles)));
        SqliteStorageSchemaTests.Sql(writer, "UPDATE conversations SET title='Next' WHERE id='a'");
        var next = Assert.Single(runtime.ReadRemoteSessions(TestContext.Current.CancellationToken,
            new(51, null, FiloSession.NewChatTitles)));
        Assert.Equal("Next", next.Conversation.Title);
    }

    private sealed class DuringTitleCheck(Action action) : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
        public int GetHashCode(string value)
        {
            if (value == "Named") action();
            return StringComparer.Ordinal.GetHashCode(value);
        }
    }
}
