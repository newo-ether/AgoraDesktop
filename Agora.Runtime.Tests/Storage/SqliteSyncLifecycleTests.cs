using System.Text.Json.Nodes;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SqliteSyncLifecycleTests
{
    private static readonly string Pair = new('c', 64);

    private static (string Root, string Remote) PairChats(SqliteConversationStore sender, SqliteConversationStore receiver)
    {
        Send(sender, "chat", "a");
        var root = sender.ShareSync(Pair, "chat");
        Assert.True(receiver.ApplySync(Pair, Assert.Single(sender.ExportSync(Pair))));
        Assert.True(receiver.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
        return (root, Assert.Single(receiver.ReadConversations()).Id);
    }

    [Fact]
    public void EmptyTrashIsAtomicAndForgettingClearsOnlyTheLocalTrash()
    {
        using var local = new SqliteConversationStore(DatabasePath());
        using var remote = new SqliteConversationStore(DatabasePath());
        var (root, _) = PairChats(local, remote);
        local.TrashSync(Pair, "chat");
        var first = Assert.Single(local.ListSyncItems(Pair));
        var later = local.RestoreSync(Pair, "chat");
        local.TrashSync(Pair, later);
        Assert.Throws<InvalidOperationException>(() => local.EmptySyncTrash(Pair, [first, first]));
        Assert.Equal(2, local.ListSyncItems(Pair).Count(x => x.Id.Length > 0));
        local.EmptySyncTrash(Pair, [first]);
        Assert.True(JsonNode.Parse(local.ReadSyncStates(Pair)[root])!["purged"]!.GetValue<bool>());
        var retained = local.RestoreSync(Pair, later);
        local.ForgetSync(Pair, clearLocalTrash: true);
        Assert.Equal(retained, Assert.Single(local.ReadConversations()).Id);
        Assert.Empty(local.ReadSyncStates(Pair));
        Assert.Single(remote.ReadConversations());
    }

    [Fact]
    public void VersionFivePreservesExistingShareAndMigratesLazily()
    {
        string path = DatabasePath();
        string root;
        using (var store = new SqliteConversationStore(path))
        {
            Send(store, "chat", "a");
            root = store.ShareSync(Pair, "chat");
        }
        using (var raw = Open(path)) Sql(raw, RemoveStateSchema + "PRAGMA user_version=5");
        using var upgraded = new SqliteConversationStore(path);
        Assert.Equal(root, Assert.Single(upgraded.SharedSync(Pair)).Value);
        Assert.Equal(2, Assert.Single(upgraded.ExportSync(Pair)).Messages.Count);
        Assert.Equal(0, JsonNode.Parse(upgraded.ReadSyncStates(Pair)[root])!["title"]!["d"]!.GetValue<int>());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".v5-*.backup.sqlite"));
    }

    [Fact]
    public void ConcurrentTitleConflictAndUnpinSurviveReplayAndExplicitResolution()
    {
        using var local = new SqliteConversationStore(DatabasePath());
        using var peer = new SqliteConversationStore(DatabasePath());
        var (root, _) = PairChats(local, peer);
        var conflict = JsonNode.Parse(peer.ReadSyncStates(Pair)[root])!;
        conflict["title"]!["a"] = 1;
        conflict["title"]!["manual"] = true;
        conflict["title"]!["value"] = "Android";
        conflict["pin"]!["a"] = 1;
        conflict["pin"]!["value"] = false;
        Assert.True(local.TryUpdateTitle("chat", "测试", "Desktop", 6));
        Assert.True(local.TryTogglePin("chat", false, 7));
        Assert.True(local.ApplySyncState(Pair, root, conflict.ToJsonString()));
        var item = Assert.Single(local.ListSyncItems(Pair));
        Assert.Equal("Android", item.Title);
        Assert.Equal("Desktop", item.OtherTitle);
        Assert.False(local.ReadSnapshot("chat")!.Conversation.Payload.Element.GetProperty("isPinned").GetBoolean());
        Assert.False(local.TryUpdateTitle("chat", "Android", "Auto", 9, manual: false));
        Assert.False(local.ApplySyncState(Pair, root, conflict.ToJsonString()));
        local.ResolveSyncTitle(Pair, "chat", "Desktop");
        Assert.False(local.ApplySyncState(Pair, root, conflict.ToJsonString()));
        Assert.Null(Assert.Single(local.ListSyncItems(Pair)).OtherTitle);
        Assert.Equal("Desktop", local.ReadSnapshot("chat")!.Conversation.Title);
    }

    [Fact]
    public void PauseAndEvictionPreventDeliveryUntilExplicitReopen()
    {
        string path = DatabasePath();
        using var sender = new SqliteConversationStore(DatabasePath());
        string root, id;
        using (var local = new SqliteConversationStore(path))
        {
            (root, id) = PairChats(sender, local);
            local.SetSyncPaused(Pair, id, true);
            Assert.Empty(local.ReadSyncStates(Pair));
            Assert.Empty(local.ExportSync(Pair));
            Assert.Single(local.SharedSync(Pair));
            Assert.False(local.CanSyncRoot(Pair, root));
            Assert.Throws<InvalidOperationException>(() => local.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
            local.SetSyncPaused(Pair, id, false);
            Assert.Throws<InvalidOperationException>(() => local.EvictSync(Pair, id, 0));
            local.EvictSync(Pair, id, local.ReadSnapshot(id)!.Conversation.DataChangedAt);
            Assert.Null(local.ReadSnapshot(id));
            Assert.Empty(local.ReadConversations());
            Assert.False(local.CanSyncRoot(Pair, root));
        }
        using var reopened = new SqliteConversationStore(path);
        Assert.True(Assert.Single(reopened.ListSyncItems(Pair)).Evicted);
        reopened.ReopenSync(Pair, id);
        Assert.Equal(root, Assert.Single(reopened.ReopeningSyncRoots(Pair)));
        Assert.True(reopened.CanSyncRoot(Pair, root));
        Assert.True(reopened.ApplySync(Pair, Assert.Single(sender.ExportSync(Pair))));
        Assert.Empty(reopened.ReopeningSyncRoots(Pair));
        Assert.Equal(2, reopened.ReadSnapshot(id)!.Messages.Count);
    }

    [Fact]
    public void PurgeRejectsStaleReplicaButPreservesOnlyUnseenChild()
    {
        using var sender = new SqliteConversationStore(DatabasePath());
        using var local = new SqliteConversationStore(DatabasePath());
        var (root, _) = PairChats(local, sender);
        string peerId = Assert.Single(sender.ReadConversations()).Id;
        var stale = Assert.Single(local.ExportSync(Pair));
        var before = local.ReadSyncStates(Pair)[root];
        Send(local, "chat", "b", "aanswer", "arun");
        sender.TrashSync(Pair, peerId);
        Assert.True(local.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
        Assert.Empty(local.ReadConversations());
        Assert.Null(local.ReadSnapshot("chat"));
        var recovery = Assert.Single(local.ListSyncItems(Pair), x => x.Recovery);
        Assert.Equal("same input 🙂", recovery.Preview);
        Assert.Throws<SyncRetentionException>(() => local.ForgetSync(Pair));
        Assert.Empty(local.ReadSelectedText(null, TestContext.Current.CancellationToken));
        Assert.Empty(local.ReadFootprints());
        Assert.False(local.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
        var restoredId = sender.RestoreSync(Pair, peerId);
        Assert.NotEqual(root, sender.SharedSync(Pair)[restoredId]);
        Assert.NotEqual(peerId, restoredId);
        sender.PurgeSync(Pair, peerId);
        Assert.True(local.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
        Assert.False(local.CanSyncRoot(Pair, root));
        Assert.False(local.ApplySyncState(Pair, root, before));
        Assert.Throws<InvalidDataException>(() => local.ApplySync(Pair, stale));
        Assert.Throws<SyncRetentionException>(() => local.ForgetSync(Pair));
        var recovered = local.SaveSyncCopy(Pair, recovery.Id);
        var copy = local.ReadSnapshot(recovered)!;
        Assert.Equal(2, copy.Messages.Count);
        Assert.Single(copy.Runs);
        Assert.Null(copy.Runs.Single().ParentRunId);
        Assert.Empty(local.SharedSync(Pair));
        Assert.Single(local.ReadConversations());
        local.ForgetSync(Pair);
        Assert.Empty(local.ReadSyncStates(Pair));
        Assert.False(local.CanSyncRoot(Pair, root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteDeleteKeepsUnpublishedInPlaceEdit(bool branch)
    {
        string path = DatabasePath();
        using var local = new SqliteConversationStore(path);
        using var peer = new SqliteConversationStore(DatabasePath());
        var (root, id) = PairChats(local, peer);
        // Race an edit against an inbound tombstone, before the next capture
        // has a chance to reissue the edited generation's portable identity.
        using (var raw = Open(path))
            Sql(raw, "UPDATE messages SET payload=json_set(payload,'$.text','offline') WHERE id='aanswer'");
        if (branch)
        {
            var graph = peer.ReadSnapshot(id)!;
            Assert.True(peer.DeleteMessageBranch(id, graph.Messages.Single(m => m.Role == StoredMessageRole.User),
                graph.MessageSelections, 100));
        }
        else peer.TrashSync(Pair, id);
        Assert.True(local.ApplySyncState(Pair, root, peer.ReadSyncStates(Pair)[root]));
        var recovery = Assert.Single(local.ListSyncItems(Pair), x => x.Recovery);
        var copy = local.ReadSnapshot(local.SaveSyncCopy(Pair, recovery.Id))!;
        Assert.Equal("offline", Assert.Single(copy.Messages).Payload.Element.GetProperty("text").GetString());
        Assert.DoesNotContain(local.ListSyncItems(Pair), x => x.Recovery);
    }

    [Fact]
    public void DeletedLastBranchDoesNotSuppressAnUnseenSibling()
    {
        using var sender = new SqliteConversationStore(DatabasePath());
        using var peer = new SqliteConversationStore(DatabasePath());
        var (root, id) = PairChats(sender, peer);
        var graph = sender.ReadSnapshot("chat")!;
        var peerGraph = peer.ReadSnapshot(id)!;
        var answer = peerGraph.Messages.Single(m => m.Role == StoredMessageRole.Model);
        Send(peer, id, "late", answer.Id, answer.RunId);
        Send(peer, id, "sibling");
        Assert.True(sender.DeleteMessageBranch("chat", graph.Messages.Single(m => m.Id == "auser"),
            graph.MessageSelections, 100));
        Assert.Empty(sender.ReadConversations());
        Assert.True(peer.ApplySyncState(Pair, root, sender.ReadSyncStates(Pair)[root]));
        var recovery = Assert.Single(peer.ListSyncItems(Pair), x => x.Recovery);
        Assert.Equal(2, peer.ReadSnapshot(id)!.Messages.Count);
        Assert.Equal(2, peer.ReadSnapshot(peer.SaveSyncCopy(Pair, recovery.Id))!.Messages.Count);
        Assert.True(sender.ApplySync(Pair, peer.ExportSyncRoot(Pair, root)!));
        Assert.Equal(2, sender.ReadSnapshot("chat")!.Messages.Count);
    }

    [Fact]
    public void BackdatedDeletionHoldsPurgeButStillRejectsStaleHistory()
    {
        using var sender = new SqliteConversationStore(DatabasePath());
        using var peer = new SqliteConversationStore(DatabasePath());
        var (root, id) = PairChats(sender, peer);
        var stale = Assert.Single(sender.ExportSync(Pair));
        var state = sender.ReadSyncStates(Pair)[root];
        using var third = new SqliteConversationStore(DatabasePath());
        Assert.Throws<InvalidOperationException>(() => third.ApplySyncState(Pair, root, state));
        sender.TrashSync(Pair, "chat");
        var deleted = JsonNode.Parse(sender.ReadSyncStates(Pair)[root])!;
        deleted["deleted"] = DateTimeOffset.UtcNow.AddDays(-31).ToUnixTimeMilliseconds();
        var json = deleted.ToJsonString();
        Assert.True(peer.ApplySyncState(Pair, root, json));
        var held = Assert.Single(peer.ListSyncItems(Pair));
        Assert.True(held.ClockHold);
        Assert.False(held.Purged);
        var restored = peer.RestoreSync(Pair, id);
        Assert.NotEqual(root, peer.SharedSync(Pair)[restored]);
        peer.PurgeSync(Pair, id);
        Assert.True(Assert.Single(peer.ListSyncItems(Pair), x => x.Root == root).Purged);
        Assert.Throws<InvalidOperationException>(() => peer.RestoreSync(Pair, id));
        Assert.False(third.ApplySyncState(Pair, root, json));
        Assert.False(Assert.Single(third.ListSyncItems(Pair)).Purged);
        Assert.False(third.ApplySyncState(Pair, root, peer.ReadSyncStates(Pair)[root]));
        Assert.True(Assert.Single(third.ListSyncItems(Pair)).Purged);
        Assert.Throws<InvalidDataException>(() => third.ApplySync(Pair, stale));
        Assert.Throws<InvalidDataException>(() => peer.ApplySyncState(Pair, root, "{}"));
        Assert.Throws<InvalidDataException>(() => peer.ApplySyncState(new string('b',64), root, state));
    }

    private const long Day = 86_400_000;
    private sealed class Clock : TimeProvider
    {
        public long Ticks = 5 * Day;
        public long Wall = 100 * Day;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Wall);
    }

    [Fact]
    public void ForwardJumpAndRebootDoNotAccelerateOrResetExpiry()
    {
        var path = DatabasePath();
        var clock = new Clock();
        string root;
        using (var store = new SqliteConversationStore(path, clock))
        {
            Send(store, "chat", "a");
            root = store.ShareSync(Pair, "chat");
            store.TrashSync(Pair, "chat");
            clock.Wall += 90 * Day;
            clock.Ticks += 10 * Day;
            Assert.True(Assert.Single(store.ListSyncItems(Pair)).ClockHold);
        }
        using var reopened = new SqliteConversationStore(path, clock);
        clock.Ticks = Day;
        var stale = JsonNode.Parse(reopened.ReadSyncStates(Pair)[root])!;
        stale["deleted"] = Day;
        Assert.True(reopened.ApplySyncState(Pair, root, stale.ToJsonString()));
        clock.Ticks = 20 * Day - 1;
        Assert.False(Assert.Single(reopened.ListSyncItems(Pair)).Purged);
        clock.Ticks++;
        Assert.Throws<InvalidOperationException>(() => reopened.RestoreSync(Pair, "chat"));
        Assert.True(Assert.Single(reopened.ListSyncItems(Pair)).Purged);
    }

    [Fact]
    public void RollbackPreservesTrashAndRestoreUntilOriginalDeadline()
    {
        var clock = new Clock();
        using var store = new SqliteConversationStore(DatabasePath(), clock);
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        store.TrashSync(Pair, "chat");
        clock.Wall -= 45 * Day;
        clock.Ticks += 31 * Day;
        Assert.True(Assert.Single(store.ListSyncItems(Pair)).ClockHold);
        var restored = store.RestoreSync(Pair, "chat");
        clock.Wall = 130 * Day;
        Assert.True(Assert.Single(store.ListSyncItems(Pair), x => x.Root == root).Purged);
        Assert.Equal(2, store.ReadSnapshot(restored)!.Messages.Count);
    }

    [Fact]
    public void VersionSixStartsObservationWithoutInventingElapsedTime()
    {
        var path = DatabasePath();
        var clock = new Clock();
        using (var store = new SqliteConversationStore(path, clock))
        {
            Send(store, "chat", "a");
            store.ShareSync(Pair, "chat");
            store.TrashSync(Pair, "chat");
        }
        using (var raw = Open(path)) Sql(raw, RemoveClockSchema + "PRAGMA user_version=6");
        clock.Wall += 40 * Day;
        clock.Ticks += 40 * Day;
        using var upgraded = new SqliteConversationStore(path, clock);
        Assert.True(Assert.Single(upgraded.ListSyncItems(Pair)).ClockHold);
        clock.Wall += 30 * Day;
        clock.Ticks += 30 * Day;
        Assert.True(Assert.Single(upgraded.ListSyncItems(Pair)).Purged);
    }

    [Fact]
    public void TextQueueDraftAndLoopFenceDestructiveActionsUntilSafe()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        store.SetQueuedMedia("chat", [new JsonObjectPayload("""{"text":"queued"}""")]);
        Assert.ThrowsAny<InvalidOperationException>(() => store.TrashSync(Pair, "chat"));
        store.SetQueuedMedia("chat", []);
        store.UpdateComposerDraft("chat", draft => draft with { Text = "draft" });
        Assert.ThrowsAny<InvalidOperationException>(() => store.TrashSync(Pair, "chat"));
        store.UpdateComposerDraft("chat", draft => draft with { Text = "" });
        var automation = new AutomationStore(Path.GetDirectoryName(DatabasePath())!, store);
        automation.StartLoop("chat", 30, 2, "sample", DateTimeOffset.UtcNow);
        Assert.ThrowsAny<InvalidOperationException>(() => store.TrashSync(Pair, "chat"));
        automation.StopLoop("chat");
        store.TrashSync(Pair, "chat");
        Assert.False(store.CanSyncRoot(Pair, root));
    }

    [Fact]
    public void RetiredGrantCannotExposeMetadataOrGrantAuthorityToDeleteLocalCopy()
    {
        using var local = new SqliteConversationStore(DatabasePath());
        using var peer = new SqliteConversationStore(DatabasePath());
        var (root, id) = PairChats(local, peer);
        var active = local.ReadSyncStates(Pair)[root];
        local.UnshareSync(Pair, "chat");
        Assert.Empty(local.ReadSyncStates(Pair));
        Assert.Throws<InvalidOperationException>(() => local.ApplySyncState(Pair, root, active));
        peer.TrashSync(Pair, id);
        peer.PurgeSync(Pair, id);
        Assert.False(local.ApplySyncState(Pair, root, peer.ReadSyncStates(Pair)[root]));
        Assert.Equal(2, local.ReadSnapshot("chat")!.Messages.Count);
        Assert.False(local.CanSyncRoot(Pair, root));
        Assert.Null(JsonNode.Parse(local.ReadSyncStates(Pair)[root])!["title"]);
    }

    [Fact]
    public void NoTrashOrEvictionWhileGeneratingAndCopyIsIndependent()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "chat", "a");
        store.ShareSync(Pair, "chat");
        var id = store.SaveSyncCopy(Pair, "chat");
        Assert.False(store.SharedSync(Pair).ContainsKey(id));
        var copy = store.ReadSnapshot(id)!;
        Assert.Equal(2, copy.Messages.Count);
        Assert.DoesNotContain(copy.Messages, m => m.Id is "aanswer" or "auser");
        Send(store, "chat", "busy", "aanswer", "arun", settle: false);
        Assert.ThrowsAny<InvalidOperationException>(() => store.TrashSync(Pair, "chat"));
        Assert.Throws<InvalidOperationException>(() => store.EvictSync(Pair, "chat", 2));
        Assert.ThrowsAny<InvalidOperationException>(() => store.SaveSyncCopy(Pair, "chat"));
        Assert.Equal(2, store.ReadSnapshot(id)!.Messages.Count);
    }
}
