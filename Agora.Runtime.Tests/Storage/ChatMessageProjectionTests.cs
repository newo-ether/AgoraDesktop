using System.Text.Json;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class ChatMessageProjectionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Valid SQLite JSON, too deep for the graph decoder. Accessing a marked row
    // proves which payloads the projection actually materializes.
    private static readonly string Marker = "{\"opaque\":" + new string('[', 70) + "0" + new string(']', 70) + "}";

    private static StoredMessage Seed(SqliteConversationStore store)
    {
        SqliteConversationSyncTests.Send(store, "c", "a");
        SqliteConversationSyncTests.Send(store, "other", "b");
        var input = new RunEffectIdentity("c", 1, "summary", 0, "input");
        store.AdmitGraph(input, new StoredRun("summary", "c", "arun", RunStatus.Active, 0, 4, 4),
            [new("compact_x", "c", "aanswer", "summary", 0, StoredMessageRole.Model, StoredMessageStatus.Sending, 4, "m")],
            [new("aanswer", "compact_x")], "m", 4, false);
        Assert.True(store.FinishRun(input, RunStatus.Completed, RunEndReason.ModelCompleted,
            [new StoredCheckpoint("compact_x", StoredMessageStatus.Success, new JsonObjectPayload("""{"text":"x"}"""))], 5, false));
        return store.ReadSnapshot("c")!.Messages.Single(m => m.Id == "compact_x");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteWithoutDisplayedRowReadsOnlyTheCurrentCompact(bool markRun)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var target = Seed(runtime.Store);
        using var raw = Open(runtime.Paths.Database);
        Sql(raw, markRun ? $"UPDATE runs SET payload='{Marker}' WHERE id='arun'" :
            $"UPDATE messages SET payload='{Marker}' WHERE id='auser'");
        Assert.ThrowsAny<JsonException>(() => runtime.Store.ReadSnapshot("c"));
        Assert.True(await runtime.DeleteCompactAsync("c", target.Id, Token));
        Assert.False(await runtime.DeleteCompactAsync("c", target.Id, Token));
        Assert.Null(runtime.Store.FindRun("c", target.RunId));
        Assert.NotNull(runtime.Store.ReadSnapshot("other"));
    }

    [Fact]
    public async Task DeleteRejectsChangedForeignAndUnreadableTargets()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var target = Seed(runtime.Store);
        Assert.False(await runtime.DeleteCompactAsync("other", target.Id, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.DeleteCompactAsync("c", "aanswer", Token));
        using var raw = Open(runtime.Paths.Database);
        Sql(raw, "UPDATE messages SET payload='{\"text\":\"y\"}' WHERE id='compact_x'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeleteCompactAsync("c", target.Id, Token, target));
        Sql(raw, $"UPDATE messages SET payload='{Marker}' WHERE id='compact_x'");
        await Assert.ThrowsAnyAsync<JsonException>(() => runtime.DeleteCompactAsync("c", target.Id, Token));
        Assert.NotNull(runtime.Store.FindRun("c", target.RunId));
    }

    [Fact]
    public void HeaderAndExactMessageMatchTheVisibleSnapshotIncludingMissingAndHiddenRows()
    {
        var path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        var target = Seed(store);
        var graph = store.ReadSnapshot("c")!;
        foreach (var message in graph.Messages)
        {
            var result = store.ReadChatMessage("c", message.Id);
            Assert.Equal(graph.Conversation, result?.Chat);
            Assert.Equal(message, result?.Message);
        }
        Assert.Null(store.ReadChatMessage("missing", target.Id));
        Assert.Null(store.ReadChatMessage("other", target.Id)?.Message);
        Assert.Null(store.ReadChatMessage("c", "COMPACT_X")?.Message);
        Assert.Equal(graph.Conversation, store.ReadChatMessage("c", "missing")?.Chat);
        Assert.Null(store.ReadChatMessage("c", "missing")?.Message);

        var pair = new string('a', 64);
        store.ShareSync(pair, "c");
        store.TrashSync(pair, "c");
        using var raw = Open(path);
        Sql(raw, $"UPDATE messages SET payload='{Marker}' WHERE id='compact_x'");
        Assert.Null(store.ReadSnapshot("c"));
        Assert.Null(store.ReadChatMessage("c", target.Id));
        Assert.NotNull(store.FindRun("c", target.RunId));
    }

    [Fact]
    public void MediaOffersRequireAnActiveLocalOwnerAndExcludeHiddenAndImportedAnswers()
    {
        var paths = DesktopRuntimeTests.Paths();
        var media = Directory.CreateDirectory(Path.Combine(paths.Root, "media"));
        var file = Path.Combine(media.FullName, "sample.png");
        File.WriteAllBytes(file, [1, 2, 3]);
        using var store = new SqliteConversationStore(paths.Database);
        SqliteConversationSyncTests.Send(store, "c", "a");
        const string link = "https://example.invalid/sample.png";
        using var raw = Open(paths.Database);
        Sql(raw, $"UPDATE messages SET payload='{{\"text\":\"![]({link})\"}}' WHERE id='aanswer'");
        var pair = new string('a', 64);
        var grant = store.ShareSync(pair, "c");
        var binding = store.AnswerMediaBinding(pair, "aanswer")!;
        bool trash = false;
        var transfers = new AnswerTransfers(store, paths.Root, () =>
        {
            // Simulate visibility changing between resolving the grant and reading the row.
            if (trash) store.TrashSync(pair, "c");
            return pair;
        });
        var slot = AnswerTransfers.Slot(AnswerTransfers.Picture, 0, link);
        transfers.Publish(binding.Local, link, AnswerTransfers.Picture, 0, file);
        var offer = transfers.Offer(pair, grant, binding.Wire, slot, AnswerTransfers.Picture);
        Assert.Equal(binding, offer?.Item1);
        Assert.Equal(file, offer?.Item2.Path);

        using var receiver = new SqliteConversationStore(DatabasePath());
        Assert.True(receiver.ApplySync(pair, Assert.Single(store.ExportSync(pair))));
        var imported = receiver.AnswerMediaBinding(pair, binding.Wire, grant)!;
        Assert.True(imported.Imported);
        var incoming = new AnswerTransfers(receiver, paths.Root, () => pair);
        incoming.Publish(imported.Local, link, AnswerTransfers.Picture, 0, file);
        Assert.Null(incoming.Offer(pair, grant, binding.Wire, slot, AnswerTransfers.Picture));
        store.UnshareSync(pair, "c");
        Assert.False(transfers.Allowed(pair, binding));
        Assert.Null(transfers.Offer(pair, grant, binding.Wire, slot, AnswerTransfers.Picture));
        var renewed = store.ShareSync(pair, "c");
        var current = store.AnswerMediaBinding(pair, "aanswer")!;
        Assert.NotNull(transfers.Offer(pair, renewed, current.Wire, slot, AnswerTransfers.Picture));
        trash = true;
        Assert.Null(transfers.Offer(pair, renewed, current.Wire, slot, AnswerTransfers.Picture));
        Assert.Null(store.ReadChatHeader("c"));
    }
}
