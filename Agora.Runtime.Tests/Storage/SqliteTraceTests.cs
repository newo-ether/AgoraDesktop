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
