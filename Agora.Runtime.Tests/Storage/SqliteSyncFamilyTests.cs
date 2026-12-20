using System.Text.Json;
using Agora.Execution;
using Agora.Runtime.Sync;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public class SqliteSyncFamilyTests
{
    private static string Id(char c) => new(c, 64);
    private static readonly string Pair = Id('f');
    private static string Plan(int version, string? value, bool desktop = false) =>
        JsonSerializer.Serialize(new { todo = new[] { new { a = desktop ? 0 : version, d = desktop ? version : 0, value } },
            goal = Array.Empty<object>() });
    private static SyncChat Graph()
    {
        string root = Id('1'), child = Id('2');
        return new(root, "root", [new(Id('3'), null, 2, 1, 2), new(Id('4'), null, 2, 1, 2)],
            [new(Id('5'), null, Id('3'), 0, 0, 4, 1, "root message", null, "{}"),
             new(Id('6'), null, Id('4'), 0, 0, 4, 1, "child message", null, "{}")], true, [],
            [new(child, root, "worker", [Id('4')], Plan(1, null)),
             new(root, null, "root", [Id('3')], Plan(1, """[{"content":"a"}]"""))],
            new Dictionary<string,string> { [Id('6')] = """{"clearGoal":true,"todos":[]}""" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteTrashProtectsUnseenChildPlan(bool edited)
    {
        using var left = new SqliteConversationStore(DatabasePath());
        using var right = new SqliteConversationStore(DatabasePath());
        var graph = Graph();
        left.ApplySync(Pair, graph);
        right.ApplySync(Pair, graph);
        if (edited)
        {
            var updated = graph.Members!.Select(m => m.Id == graph.Root ? m :
                m with { Plan = Plan(2, """[{"content":"later"}]""") }).ToArray();
            right.ApplySync(Pair, graph with { Members = updated });
        }
        left.TrashSync(Pair, left.SyncConversationId(Pair, graph.Root)!);
        var tombstone = left.ReadSyncStates(Pair)[graph.Root];
        Assert.True(right.ApplySyncState(Pair, graph.Root, tombstone));
        Assert.False(right.ApplySyncState(Pair, graph.Root, tombstone));
        Assert.Equal(edited ? 1 : 0, right.ListSyncItems(Pair).Count(x => x.Recovery));
    }

    [Fact]
    public void TreeIsAtomicIdempotentAndReopensWithOriginalOwnership()
    {
        var path = DatabasePath();
        var graph = Graph();
        using (var store = new SqliteConversationStore(path))
        {
            Assert.True(store.ApplySync(Pair, graph));
            Assert.False(store.ApplySync(Pair, graph));
            Assert.Single(store.SharedSync(Pair));
        }
        using var reopened = new SqliteConversationStore(path);
        var id = reopened.SyncConversationId(Pair, graph.Root)!;
        var child = Assert.Single(reopened.ReadAgents(id));
        Assert.Single(reopened.ReadSnapshot(id)!.Messages);
        Assert.Single(reopened.ReadSnapshot(child.Id)!.Messages);
        Assert.ThrowsAny<InvalidOperationException>(() => reopened.ShareSync(Pair, child.Id));
        Assert.ThrowsAny<InvalidOperationException>(() => reopened.DeleteConversation(child));
        var copy = reopened.SaveSyncCopy(Pair, id);
        Assert.NotEqual(child.Id, Assert.Single(reopened.ReadAgents(copy)).Id);
        var sent = reopened.ExportSyncRoot(Pair, graph.Root)!;
        Assert.Equal(graph.Snapshots, sent.Snapshots);
        reopened.EvictSync(Pair, id, reopened.ReadSnapshot(id)!.Conversation.DataChangedAt);
        Assert.Null(reopened.ReadChatHeader(child.Id));
        Assert.Empty(reopened.SharedSync(Pair));
        Assert.Single(reopened.ReadAgents(copy));
        reopened.ReopenSync(Pair, id);
        Assert.True(reopened.ApplySync(Pair, graph));
        Assert.Single(reopened.ReadAgents(id));
    }

    [Fact]
    public void PlanOnlyChangesRetainConcurrentHeadsAndIgnoreOlderReplays()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        var graph = Graph();
        SyncChat Replace(string plan) => graph with { Members = graph.Members!.Select(m =>
            m.Parent == null ? m with { Plan = plan } : m).ToArray() };
        Assert.True(store.ApplySync(Pair, graph));
        var clear = Replace(Plan(2, null));
        Assert.True(store.ApplySync(Pair, clear));
        Assert.False(store.ApplySync(Pair, graph));
        var chat = store.ReadChatHeader(store.SyncConversationId(Pair, graph.Root)!);
        Assert.Empty(DesktopRuntime.ReadPlan(chat).Todos);
        var concurrent = Replace(Plan(1, """[{"content":"b"}]""", true));
        Assert.True(store.ApplySync(Pair, concurrent));
        Assert.False(store.ApplySync(Pair, clear));
        var exported = store.ExportSyncRoot(Pair, graph.Root)!;
        using var plan = JsonDocument.Parse(exported.Members!.Single(m => m.Parent == null).Plan);
        Assert.Equal(2, plan.RootElement.GetProperty("todo").GetArrayLength());
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, Replace(Plan(2, "[]"))));
    }

    [Fact]
    public void RejectDanglingCycleCrossOwnerAndChangedSnapshotWithoutPartialRows()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        var graph = Graph();
        var child = graph.Members![0];
        foreach (var invalid in new[] { child with { Parent = child.Id }, child with { Parent = Id('a') },
            child with { Runs = [Id('3')] } })
            Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, graph with { Members = [invalid, graph.Members[1]] }));
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, graph with {
            Messages = [graph.Messages[0], graph.Messages[1] with { ParentId = Id('5') }] }));
        Assert.Empty(store.SharedSync(Pair));
        Assert.True(store.ApplySync(Pair, graph));
        Assert.Throws<InvalidDataException>(() => store.ApplySync(Pair, graph with {
            Snapshots = new Dictionary<string,string> { [Id('6')] = "{}" } }));
        Assert.Equal(graph.Snapshots, store.ExportSyncRoot(Pair, graph.Root)!.Snapshots);
    }
}
