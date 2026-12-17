using System.Security.Cryptography;
using System.Text.Json;
using Agora.Execution;
using Agora.Runtime.Sync;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteConversationTreeTests
{
    private static readonly string Pair = new('a', 64);
    private static string Id(int number) => number.ToString("x64");

    private static string PrivatePath()
    {
        var directory = Directory.CreateDirectory(Path.Combine(TestStorage.Root, Guid.NewGuid().ToString("N")));
        return Path.Combine(directory.FullName, "test.sqlite");
    }

    private static SyncChat Tree()
    {
        var path = Path.ChangeExtension(DatabasePath(), ".png");
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGNgYAAAAAMAASsJTYQAAAAASUVORK5CYII=");
        File.WriteAllBytes(path, bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var link = "agora-media:" + hash;
        var image = new { path = link, mimeType = "image/png", sizeBytes = bytes.Length, width = 1, height = 1 };
        var input = JsonSerializer.Serialize(new
        {
            images = new[] { link }, consumedAtPass = 2,
            attachmentMeta = new { items = new[] { new { originalUri = link, type = "image", file_name = "示例.png",
                mime_type = "image/png", image_index = 0, imageArtifacts = new[] { image } } } }
        });
        var tool = JsonSerializer.Serialize(new { kind = "tool", segments = new[] { new
        {
            type = "tool", toolName = "makeImage", toolArgs = "{}", toolCallId = "call1", toolState = "succeeded",
            toolResult = "Image", toolImages = new[] { image }
        } } });
        var result = JsonSerializer.Serialize(new { kind = "result", segments = new[] { new
        {
            type = "tool", toolCallId = "call1", toolRoundId = Id(4), toolResult = "Image"
        } } });
        return new(Id(1), "Tree", [new(Id(2), null, 2, 1, 8), new(Id(7), Id(2), 2, 10, 11)],
            [
                new(Id(3), null, Id(2), 0, 0, 4, 1, "Generate", null, input),
                new(Id(4), Id(3), Id(2), 1, 1, 4, 2, "", "GPT 6.3 Astra", tool),
                new(Id(5), Id(4), Id(2), 2, 0, 4, 3, "Image", null, result),
                new(Id(6), Id(5), Id(2), 3, 1, 4, 4, "Done", null, """{"thoughts":"Idea","tokenCount":3}"""),
                new(Id(8), Id(3), Id(7), 0, 1, 4, 10, "Other branch", null, """{"kind":"compact"}""")
            ], true, [new(hash, bytes.Length, path)]);
    }

    [Fact]
    public void FirstSelectionFollowsTheParallelToolResultWithAContinuation()
    {
        using var store = new SqliteConversationStore(PrivatePath());
        const string result = """{"kind":"result"}""";
        var tree = new SyncChat(Id(1), "Parallel", [new(Id(2), null, 2, 1, 8)],
            [
                new(Id(3), null, Id(2), 0, 0, 4, 1, "Input", null),
                new(Id(4), Id(3), Id(2), 1, 1, 4, 2, "Two tasks", null),
                new(Id(5), Id(4), Id(2), 2, 0, 4, 3, "First", null, result),
                new(Id(6), Id(4), Id(2), 3, 0, 4, 4, "Second", null, result),
                new(Id(7), Id(6), Id(2), 4, 1, 4, 5, "Final", null)
            ], true);
        Assert.True(store.ApplySync(Pair, tree));
        var snapshot = store.ReadSnapshot(Assert.Single(store.FullSync(Pair)).Key)!;
        var reply = snapshot.Messages.Single(row => row.RunSequence == 4);
        var call = snapshot.Messages.Single(row => row.RunSequence == 1);
        Assert.Equal(reply.ParentId, snapshot.MessageSelections.Single(s => s.ParentId == call.Id).ChildId);
    }

    [Fact]
    public void ReceivedRoundDisplaysItsManagedImageAndFinalTextOnceAfterReopening()
    {
        var path = PrivatePath();
        var tree = Tree();
        var detail = JsonSerializer.Serialize(new
        {
            segments = new object[] {
                new { type = "tool", toolRoundId = Id(4), toolCallId = "call1" },
                new { type = "answer", content = "Done" }
            }
        });
        var chat = tree with { Messages = tree.Messages.Select(m => m.Id == Id(6) ? m with { Detail = detail } : m).ToArray() };
        using (var initial = new SqliteConversationStore(path)) Assert.True(initial.ApplySync(Pair, chat));
        using var store = new SqliteConversationStore(path);
        var graph = store.ReadSnapshot(Assert.Single(store.FullSync(Pair)).Key)!;
        var visible = DesktopRuntime.SelectedMessages(graph).Where(DesktopRuntime.IsVisibleMessage).ToArray();
        Assert.Equal(2, visible.Length);
        var display = DesktopRuntime.ResolveDisplayMessage(graph, visible[1]);
        var parts = display.Payload.Element.GetProperty("segments");
        Assert.Equal("Image", parts[0].GetProperty("toolResult").GetString());
        var imagePath = parts[0].GetProperty("toolImages")[0].GetProperty("path").GetString()!;
        Assert.NotEqual(Assert.Single(chat.Blobs!).Path, imagePath);
        Assert.Equal(File.ReadAllBytes(chat.Blobs![0].Path), File.ReadAllBytes(imagePath));
        Assert.Equal("Done", parts[1].GetProperty("content").GetString());
        Assert.Equal(chat.Messages.ToArray(), Assert.Single(store.ExportSync(Pair)).Messages.ToArray());
    }

    [Fact]
    public void TreePreservesBranchesAndInertToolsWithOneDurableManagedCopy()
    {
        var path = PrivatePath();
        var chat = Tree();
        var source = Assert.Single(chat.Blobs!);
        using (var first = new SqliteConversationStore(path))
        {
            Assert.True(first.CanReceiveFull(Pair, chat.Root));
            Assert.True(first.ApplySync(Pair, chat with { Messages = chat.Messages.Reverse().ToArray() }));
            Assert.False(first.CanReceiveFull(Id(100), chat.Root));
        }
        using var store = new SqliteConversationStore(path);
        var id = Assert.Single(store.FullSync(Pair)).Key;
        var snapshot = store.ReadSnapshot(id)!;
        Assert.All(snapshot.Runs, run => Assert.False(run.IsLive));
        Assert.Equal(5, snapshot.Messages.Count);
        var user = snapshot.Messages.Single(m => m.ParentId == null);
        Assert.Equal(2, user.ConsumedAtPass);
        var tool = snapshot.Messages.Single(m => m.Id.StartsWith("tool_", StringComparison.Ordinal));
        var result = snapshot.Messages.Single(m => m.Id.StartsWith("result_", StringComparison.Ordinal));
        Assert.Equal(tool.Id, result.Payload.Element.GetProperty("segments")[0].GetProperty("toolRoundId").GetString());
        Assert.Equal(2, snapshot.Messages.Count(m => m.ParentId == user.Id));
        Assert.Contains(snapshot.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        var local = user.Payload.Element.GetProperty("images")[0].GetString()!;
        using var parsed = JsonDocument.Parse(user.Payload.Element.GetProperty("attachmentMeta").GetString()!);
        Assert.Equal(local, parsed.RootElement.GetProperty("items")[0].GetProperty("originalUri").GetString());
        Assert.Equal(local, tool.Payload.Element.GetProperty("segments")[0].GetProperty("toolImages")[0].GetProperty("path").GetString());
        Assert.NotEqual(source.Path, local);
        Assert.Equal(File.ReadAllBytes(source.Path), File.ReadAllBytes(local));
        Assert.False(store.ApplySync(Pair, chat));
        var echo = Assert.Single(store.ExportSync(Pair));
        Assert.Equal(chat.Messages.ToArray(), echo.Messages.ToArray());
        Assert.Equal(local, Assert.Single(echo.Blobs!).Path);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(local)!));
        Assert.True(store.DeleteConversation(snapshot.Conversation));
        Assert.False(store.CanReceiveFull(Pair, chat.Root));
        Assert.False(File.Exists(local));
        Assert.True(File.Exists(source.Path));
    }

    [Fact]
    public void DeletedBranchDropsCachedContentWithoutAllowingResurrection()
    {
        var path = PrivatePath();
        using var store = new SqliteConversationStore(path);
        var chat = Tree();
        Assert.True(store.ApplySync(Pair, chat));
        var id = Assert.Single(store.SharedSync(Pair)).Key;
        var graph = store.ReadSnapshot(id)!;
        var target = graph.Messages.Single(row => row.RunSequence == 3);
        Assert.True(store.DeleteMessageBranch(id, target, graph.MessageSelections, 100));
        using var raw = Open(path);
        using var query = raw.CreateCommand();
        query.CommandText = "SELECT count(*) FROM sync_details WHERE wire LIKE '%Idea%'";
        Assert.Equal(0L, query.ExecuteScalar());
        Assert.Null(store.ExportSyncRoot(Pair, chat.Root));
        Assert.ThrowsAny<InvalidOperationException>(() => store.ApplySync(Pair, chat));
    }

    [Fact]
    public async Task SyncedToolsCompileAsArchivedTextAcrossDifferentProviderLayouts()
    {
        using var store = new SqliteConversationStore(PrivatePath());
        var chat = Tree();
        var rows = chat.Messages.Select(row => row.Sequence switch
        {
            0 => row with { Detail = null },
            1 => row with { Detail = """
                {"kind":"tool","segments":[{"type":"tool","toolName":"lookup","toolArgs":"{}","toolCallId":"c1"}]}
                """ },
            2 => row with { Detail = """{"kind":"result"}""", Text = "Historical result" },
            3 => row with { Detail = """
                {"segments":[{"type":"tool","toolName":"lookup","toolResultText":"Visible card"}]}
                """ },
            _ => row
        }).ToArray();
        Assert.True(store.ApplySync(Pair, chat with { Messages = rows, Blobs = null }));
        var graph = store.ReadSnapshot(Assert.Single(store.SharedSync(Pair)).Key)!;
        var answer = graph.Messages.Single(m => m.RunSequence == 3);
        var config = new OpenAiChatConfiguration(new Uri("https://mock.invalid/v1"), "test");
        var request = await OpenAiChatContext.CompileAsync(graph, answer.Id, config, TestContext.Current.CancellationToken);
        var messages = request.Payload.GetProperty("messages");
        Assert.Contains("lookup", messages.GetRawText());
        Assert.Contains("Historical result", messages.GetRawText());
        Assert.Contains("Visible card", messages.GetRawText());
        Assert.Contains("Done", messages.GetRawText());
        Assert.DoesNotContain("Other branch", messages.GetRawText());
        foreach (var message in messages.EnumerateArray())
        {
            Assert.False(message.TryGetProperty("tool_calls", out _));
            Assert.NotEqual("tool", message.GetProperty("role").GetString());
        }
    }

    [Fact]
    public void ExistingV4GrantAutomaticallyIncludesHistoryOnlyForTheActivePair()
    {
        var path = DatabasePath();
        SyncChat text;
        using (var old = new SqliteConversationStore(path))
        {
            Send(old, "c", "a");
            old.ShareSync(Pair, "c", full: false);
            text = Assert.Single(old.ExportSync(Pair));
        }
        using (var raw = Open(path)) Sql(raw, RemoveRichSyncSchema + "PRAGMA user_version=4");
        using var local = new SqliteConversationStore(path);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v4-*.backup.sqlite"));
        Assert.Empty(local.FullSync(Pair));
        Assert.Equal(text.Messages.ToArray(), Assert.Single(local.ExportSync(Pair)).Messages.ToArray());
        using var remote = new SqliteConversationStore(DatabasePath());
        Assert.True(remote.ApplySync(Pair, text));
        var remoteId = Assert.Single(remote.SharedSync(Pair)).Key;
        local.IncludeSharedHistory(Pair);
        Assert.Equal(text.Root, local.FullSync(Pair)["c"]);
        var rich = Assert.Single(local.ExportSync(Pair));
        Assert.True(rich.Full);
        Assert.Contains(rich.Messages, m => m.Detail?.Contains("private thinking") == true);
        Assert.False(remote.CanReceiveFull(Pair, rich.Root));
        Assert.Throws<InvalidOperationException>(() => remote.ApplySync(Pair, rich));
        Assert.Empty(remote.FullSync(Pair));
        remote.IncludeSharedHistory(Id(100));
        Assert.Empty(remote.FullSync(Pair));
        remote.IncludeSharedHistory(Pair);
        Assert.Equal(text.Root, remote.FullSync(Pair)[remoteId]);
        Assert.True(remote.CanReceiveFull(Pair, rich.Root));
        Assert.True(remote.ApplySync(Pair, rich));
        Assert.False(remote.ApplySync(Pair, text));
        Assert.Equal(rich.Messages.ToArray(), Assert.Single(remote.ExportSync(Pair)).Messages.ToArray());
        remote.ForgetSync(Pair);
        remote.IncludeSharedHistory(Pair);
        Assert.Empty(remote.FullSync(Pair));
        Assert.False(remote.CanReceiveFull(Pair, rich.Root));
    }

    [Fact]
    public void LocalToolFieldsAndManagedAttachmentsAreProjectedWithoutProviderStateOrPaths()
    {
        var path = PrivatePath();
        var media = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "media"));
        var source = Path.Combine(media.FullName, "source.txt");
        File.WriteAllText(source, "payload");
        var body = JsonSerializer.Serialize(new
        {
            text = "message",
            attachmentMeta = JsonSerializer.Serialize(new { items = new[] { new
                { type = "file", file_name = source, originalUri = source, sandbox_path = "private location" } } }),
            segments = new[] { new { type = "tool", toolName = "example", toolArgs = """{"apiKey":"private credential"}""",
                toolResult = source, toolTarget = "private target", signature = "private signature", toolState = "running" } }
        });
        using var store = new SqliteConversationStore(path);
        Send(store, "c", "a", payload: body);
        Assert.ThrowsAny<InvalidOperationException>(() => store.ShareSync(Pair, "c", full: false));
        var root = store.ShareSync(Pair, "c");
        var chat = store.ExportSyncRoot(Pair, root)!;
        var user = chat.Messages.Single(m => m.Role == 0);
        Assert.DoesNotContain("private", user.Detail);
        Assert.DoesNotContain(media.Parent!.Name, user.Detail);
        Assert.Contains("source.txt", user.Detail);
        Assert.Contains("agora-media:", user.Detail);
        Assert.Contains("[redacted]", user.Detail);
        Assert.Contains("stopped", user.Detail);
        Assert.Equal(source, Assert.Single(chat.Blobs!).Path);
        using var recipient = new SqliteConversationStore(PrivatePath());
        Assert.True(recipient.ApplySync(Pair, chat));
        Assert.False(store.ApplySync(Pair, Assert.Single(recipient.ExportSync(Pair))));
        File.WriteAllText(source, "changed");
        Assert.Null(store.ExportSyncRoot(Pair, root));
    }

    [Fact]
    public void MalformedAndUndeclaredReferencesCannotPublishFilesOrHistory()
    {
        var path = PrivatePath();
        using var store = new SqliteConversationStore(path);
        var tree = Tree();
        var source = Assert.Single(tree.Blobs!);
        var tampered = Path.ChangeExtension(DatabasePath(), ".bin");
        File.WriteAllBytes(tampered, new byte[source.Size]);
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, tree with { Blobs = [source with { Path = tampered }] }));
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, tree with { Blobs = null }));
        foreach (var invalid in new[]
        {
            """{"images":["C:\\sensitive"]}""", """{"images":["file:///tmp/local"]}""",
            """{"segments":[{"type":"tool","toolArgs":"password=secret"}]}""",
            """{"segments":[{"type":"tool","toolState":"running"}]}""",
            """{"kind":0}""",
            """{"thoughts":"one","thoughts":"two"}""",
            """{"segments":[{"type":"tool","toolTarget":"local"}]}""",
            """{"segments":[{"type":"tool","toolRoundId":"unknown"}]}"""
        })
        {
            var rows = tree.Messages.Select(m => m.Id == Id(6) ? m with { Detail = invalid } : m).ToArray();
            Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, tree with { Messages = rows }));
        }
        using (var raw = Open(path))
            Sql(raw, "CREATE TRIGGER deny BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'denied'); END");
        Assert.Throws<SqliteException>(() => store.ApplySync(Pair, tree));
        Assert.Empty(store.SharedSync(Pair));
        Assert.Empty(store.ReadConversations());
        Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!, "media"), "*", SearchOption.AllDirectories));
        Assert.True(File.Exists(source.Path));
    }

    [Fact]
    public void ExternalAttachmentCannotBeShared()
    {
        using var store = new SqliteConversationStore(PrivatePath());
        var source = Tree().Blobs![0];
        Send(store, "c", "a", payload: JsonSerializer.Serialize(new { text = "hi", images = new[] { source.Path } }));
        Assert.Throws<InvalidDataException>(() => store.ShareSync(Pair, "c", true));
        Assert.Empty(store.SharedSync(Pair));
    }
}
