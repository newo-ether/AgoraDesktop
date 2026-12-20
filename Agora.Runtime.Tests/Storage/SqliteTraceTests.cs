using System.Security.Cryptography;
using System.Text.Json;
using Agora.Runtime.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteTraceTests
{
    private static readonly string Pair = new('c', 64);

    private static string Trace(string args, string result, string thoughts) => JsonSerializer.Serialize(new
    {
        text = "example",
        thoughts,
        segments = new object[]
        {
            new { type = "thought", content = thoughts },
            new { type = "tool", toolName = "example", toolArgs = args, toolResult = result,
                toolResultText = result, toolStructuredResult = args, toolState = "succeeded", toolTarget = "private" },
            new { type = "citation", content = """{"url":"https://example.org/path","title":"reference"}""" }
        },
        headers = "private", runtimeLog = "private", apiKey = "private", signature = "private"
    });

    private static void ReplaceTrace(string path, string body)
    {
        using var raw = Open(path);
        using var command = raw.CreateCommand();
        command.CommandText = "UPDATE messages SET payload=$body WHERE id='auser'";
        command.Parameters.AddWithValue("$body", body);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void SetLegacySeal(string path, SyncMessage projected)
    {
        // 1.0.0 stored a seal of just the local projection, without the original trace.
        using var raw = Open(path);
        using var command = raw.CreateCommand();
        command.CommandText = "UPDATE sync_details SET commitment=$seal WHERE portable=$id";
        command.Parameters.AddWithValue("$seal", SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(projected.Detail)));
        command.Parameters.AddWithValue("$id", projected.Id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Fact]
    public void OnlyPreviouslyPublishedPlaceholdersSurviveUpgradeAndReplay()
    {
        string path = DatabasePath();
        using var peer = new SqliteConversationStore(DatabasePath());
        SyncChat original;
        using (var old = new SqliteConversationStore(path))
        {
            Send(old, "c", "a", payload: Trace("{}", "[redacted]", "[redacted]"));
            old.ShareSync(Pair, "c");
            original = Assert.Single(old.ExportSync(Pair));
            Assert.True(peer.ApplySync(Pair, original));
        }
        SetLegacySeal(path, original.Messages.Single(m => m.Role == 0));
        ReplaceTrace(path, Trace("password=first", "/tmp/test", "token=thought"));
        using (var upgraded = new SqliteConversationStore(path))
        {
            var replay = Assert.Single(upgraded.ExportSync(Pair));
            Assert.Equal(original.Messages.ToArray(), replay.Messages.ToArray());
            Assert.False(peer.ApplySync(Pair, replay));
            Assert.Single(Assert.Single(peer.ExportSync(Pair)).Runs);
            Send(upgraded, "c", "b", "aanswer", "arun", Trace("password=new", "/tmp/new", "token=new"));
            var next = Assert.Single(upgraded.ExportSync(Pair));
            Assert.Equal(2, next.Runs.Count);
            Assert.True(peer.ApplySync(Pair, next));
            var roundTrip = Assert.Single(peer.ExportSync(Pair));
            Assert.Equal(4, roundTrip.Messages.Count);
            Assert.Equal(next.Messages.ToArray(), roundTrip.Messages.ToArray());
            var trace = roundTrip.Messages.Single(m => m.Detail?.Contains("password=new") == true);
            Assert.Contains("/tmp/new", trace.Detail);
            Assert.Contains("token=new", trace.Detail);
            Assert.Contains("https://example.org/path", trace.Detail);
            Assert.DoesNotContain("private", trace.Detail);
        }

        // A later edit would produce the same 1.0.0 placeholders. It is a real revision.
        ReplaceTrace(path, Trace("password=second", "/tmp/test", "token=thought"));
        using var reopened = new SqliteConversationStore(path);
        var revised = Assert.Single(reopened.ExportSync(Pair));
        Assert.Contains(revised.Messages, m => m.Detail?.Contains("password=second") == true);
        Assert.DoesNotContain(revised.Runs, r => r.Id == original.Runs[0].Id);
    }

    [Fact]
    public void NewProtocolRestoresRawTraceTargetAndUsageInPlaceWithoutDiscardingLocalData()
    {
        string path = DatabasePath();
        string remotePath = DatabasePath();
        using var peer = new SqliteConversationStore(remotePath);
        using var source = new SqliteConversationStore(path);
        Send(source, "c", "a", payload: Trace("{}", "[redacted]", "[redacted]"));
        string root = source.ShareSync(Pair, "c");
        var published = Assert.Single(source.ExportSync(Pair));
        Assert.True(peer.ApplySync(Pair, published));
        var original = published.Messages.Single(m => m.Role == 0);
        using (var raw = Open(remotePath))
            Sql(raw, """
                UPDATE messages SET payload=json_set(payload,'$.segments[1].providerMetadata','local-only')
                WHERE parent_id IS NULL
                """);
        SetLegacySeal(path, original);
        ReplaceTrace(path, Trace("password=first", "/tmp/test", "token=thought"));
        using (var raw = Open(path))
            Sql(raw, """
                UPDATE messages SET payload=json_set(payload,'$.inputTokenCount',42,'$.cachedInputTokenCount',7,
                  '$.cacheWriteInputTokenCount',2,'$.uncachedInputTokenCount',33,'$.outputTokenCount',12,
                  '$.reasoningTokenCount',3,'$.generationDurationMs',3000) WHERE id='auser'
                """);
        Assert.Equal(published.Messages, Assert.Single(source.ExportSync(Pair)).Messages);
        var refreshed = source.ExportSyncRoot(Pair, root, null, true)!;
        var trace = refreshed.Messages.Single(m => m.Id == original.Id);
        Assert.Contains("password=first", trace.Detail);
        Assert.Contains("token=thought", trace.Detail);
        Assert.Contains("/tmp/test", trace.Detail);
        Assert.Contains("toolTarget", trace.Detail);
        Assert.DoesNotContain("headers", trace.Detail);
        Assert.DoesNotContain("apiKey", trace.Detail);
        Assert.Equal(published.Runs, refreshed.Runs);
        Assert.False(source.ApplySync(Pair, published, true));
        Assert.True(peer.ApplySync(Pair, refreshed, true));
        Assert.False(peer.ApplySync(Pair, published, true));
        Assert.False(peer.ApplySync(Pair, refreshed, true));
        Assert.Equal(refreshed.Messages, peer.ExportSyncRoot(Pair, root, null, true)!.Messages);
        var graph = peer.ReadSnapshot(Assert.Single(peer.FullSync(Pair)).Key)!;
        var payload = graph.Messages.Single(m => m.ParentId == null).Payload.Element;
        Assert.Equal(3000L, payload.GetProperty("generationDurationMs").GetInt64());
        Assert.Equal(42, payload.GetProperty("inputTokenCount").GetInt32());
        Assert.Equal("private", payload.GetProperty("segments")[1].GetProperty("toolTarget").GetString());
        Assert.Equal("local-only", payload.GetProperty("segments")[1].GetProperty("providerMetadata").GetString());
        Assert.DoesNotContain("local-only", trace.Detail);
        var forged = refreshed with { Messages = refreshed.Messages.Select(m => m == trace
            ? m with { Detail = m.Detail!.Replace("password=first", "password=second") } : m).ToArray() };
        Assert.Throws<InvalidDataException>(() => peer.ApplySync(Pair, forged, true));
        Assert.Equal(refreshed.Messages, peer.ExportSyncRoot(Pair, root, null, true)!.Messages);
    }

    [Fact]
    public void NewLiteralPlaceholdersDoNotHideRealEdits()
    {
        string path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        Send(store, "c", "a", payload: Trace("{}", "[redacted]", "[redacted]"));
        store.ShareSync(Pair, "c");
        ReplaceTrace(path, Trace("password=new", "/tmp/new", "token=thought"));
        var edited = Assert.Single(store.ExportSync(Pair));
        Assert.Contains(edited.Messages, m => m.Detail?.Contains("password=new") == true);
    }

    [Fact]
    public void ProtocolResultTextAndItsDetailMustBothMatchLegacyProjection()
    {
        string path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        Send(store, "c", "a");
        Send(store, "c", "b", "aanswer", "arun",
            """{"text":"[redacted]","segments":[{"type":"tool","toolResult":"[redacted]"}]}""");
        store.ShareSync(Pair, "c");
        var original = Assert.Single(store.ExportSync(Pair));
        var result = original.Messages.Single(m => m.Text == "[redacted]");
        SetLegacySeal(path, result);
        using (var raw = Open(path))
            Sql(raw, "UPDATE messages SET payload=json_set(payload,'$.text','/tmp/path','$.segments[0].toolResult','/tmp/path') WHERE id='buser'");
        Assert.Equal(original.Messages.ToArray(), Assert.Single(store.ExportSync(Pair)).Messages.ToArray());
        using (var raw = Open(path))
            Sql(raw, "UPDATE messages SET payload=json_set(payload,'$.text','/tmp/other') WHERE id='buser'");
        Assert.Contains(Assert.Single(store.ExportSync(Pair)).Messages, m => m.Text == "/tmp/other");
    }
}
