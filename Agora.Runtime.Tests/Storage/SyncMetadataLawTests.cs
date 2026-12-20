using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using Xunit;
using static Agora.Runtime.Tests.SqliteConversationSyncTests;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests;

public sealed class SyncMetadataLawTests
{
    private static readonly string Pair = new('c', 64);

    private static string State(string root, int d, int a, string value, bool pinned, bool manual = true, string? other = null) =>
        JsonSerializer.Serialize(new
        {
            root, title = new { d, a, manual, value, other }, pin = new { d, a, value = pinned },
            deleted = 0, purged = false, seen = Array.Empty<string>(), removed = Array.Empty<string>()
        });

    [Fact]
    public void SupersededSiblingCannotWinAfterConcurrentMergeAndResolution()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        var first = State(root, 1, 0, "Alpha", false);
        var second = State(root, 0, 1, "Beta", true);
        var later = State(root, 2, 0, "Gamma", true);
        store.ApplySyncState(Pair, root, first);
        store.ApplySyncState(Pair, root, second);
        var conflict = store.ReadSyncStates(Pair)[root];
        store.ApplySyncState(Pair, root, later);
        var item = Assert.Single(store.ListSyncItems(Pair));
        Assert.Equal("Beta", item.Title);
        Assert.Equal("Gamma", item.OtherTitle);
        Assert.True(store.ReadSnapshot("chat")!.Conversation.Payload.Element.GetProperty("isPinned").GetBoolean());
        Assert.False(store.ApplySyncState(Pair, root, first));
        store.ResolveSyncTitle(Pair, "chat", "Beta");
        Assert.False(store.ApplySyncState(Pair, root, conflict));
        Assert.False(store.ApplySyncState(Pair, root, later));
        Assert.Null(Assert.Single(store.ListSyncItems(Pair)).OtherTitle);
    }

    [Fact]
    public void AndroidFrontierWithOmittedDefaultsAndIntersectingDeletions()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        var android = $$$"""
            {"root":"{{{root}}}",
             "title":{"d":1,"a":1,"manual":true,"value":"Alpha","other":"Beta","candidates":[
                {"d":0,"a":1,"manual":true,"value":"Beta"},{"d":1,"a":0,"manual":true,"value":"Alpha"}]},
             "pin":{"d":1,"a":1,"value":false,"candidates":[{"d":0,"a":1,"value":true},{"d":1,"a":0,"value":false}]},
             "deleted":0,"purged":false,"seen":[],"removed":[]}
            """;
        Assert.True(store.ApplySyncState(Pair, root, android));
        Assert.False(store.ApplySyncState(Pair, root, android));
        Assert.Equal("Beta", Assert.Single(store.ListSyncItems(Pair)).OtherTitle);
        store.TrashSync(Pair, "chat");
        var deletion = JsonNode.Parse(store.ReadSyncStates(Pair)[root])!;
        var seen = deletion["seen"]!.AsArray();
        Assert.NotEmpty(seen);
        seen.RemoveAt(0);
        var earlier = deletion["deleted"]!.GetValue<long>() - 100;
        deletion["deleted"] = earlier;
        store.ApplySyncState(Pair, root, deletion.ToJsonString());
        var merged = JsonNode.Parse(store.ReadSyncStates(Pair)[root])!;
        Assert.True(JsonNode.DeepEquals(seen, merged["seen"]));
        Assert.Equal(earlier, merged["deleted"]!.GetValue<long>());
        Assert.False(store.ApplySyncState(Pair, root, android));
    }

    [Fact]
    public void RegisterLawsAcrossReorderedLegacyAndNewStates()
    {
        string path = DatabasePath();
        using var store = new SqliteConversationStore(path);
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        using var raw = Open(path);
        // Exercise the real storage and wire boundary for each independent grouping.
        string Join(string x, string y)
        {
            using var reset = raw.CreateCommand();
            reset.CommandText = "UPDATE sync_states SET state=$state WHERE root=$root";
            reset.Parameters.AddWithValue("$state", x);
            reset.Parameters.AddWithValue("$root", root);
            Assert.Equal(1, reset.ExecuteNonQuery());
            store.ApplySyncState(Pair, root, y);
            return store.ReadSyncStates(Pair)[root];
        }
        var rng = new Random(2301);
        string Sample() => State(root, rng.Next(5), rng.Next(5), "title-" + rng.Next(8),
            rng.Next(2) == 0, rng.Next(2) == 0);
        for (int i = 0; i < 64; i++)
        {
            var x = i % 5 == 0 ? State(root, 1, 1, "B", true, other: "Z") : Sample();
            var y = Sample();
            var z = Sample();
            var xy = Join(x, y);
            Assert.Equal(xy, Join(y, x));
            Assert.Equal(xy, Join(xy, xy));
            Assert.Equal(Join(xy, z), Join(x, Join(y, z)));
        }
    }

    [Fact]
    public void InconsistentOrRedundantCandidatesAreRejectedBeforeMutation()
    {
        using var store = new SqliteConversationStore(DatabasePath());
        Send(store, "chat", "a");
        var root = store.ShareSync(Pair, "chat");
        store.ApplySyncState(Pair, root, State(root, 1, 0, "Alpha", false));
        store.ApplySyncState(Pair, root, State(root, 0, 1, "Beta", true));
        string conflict = store.ReadSyncStates(Pair)[root];
        void Reject(Action<JsonNode> change)
        {
            var invalid = JsonNode.Parse(conflict)!;
            change(invalid);
            Assert.Throws<InvalidDataException>(() => store.ApplySyncState(Pair, root, invalid.ToJsonString()));
            Assert.Equal(conflict, store.ReadSyncStates(Pair)[root]);
        }
        Reject(s => s["title"]!["value"] = "Fake");
        Reject(s => s["title"]!["other"] = null);
        Reject(s => s["title"]!["d"] = 2);
        Reject(s => s["title"]!["candidates"]![1]!["d"] = 0);
        Reject(s => s["title"]!["candidates"]![1] = null);
        Reject(s => s["pin"]!["value"] = true);
        Reject(s => s["pin"]!["a"] = 2);
        Reject(s => s["pin"]!["candidates"]!.AsArray().RemoveAt(0));
        Reject(s => s["pin"]!["candidates"]!.AsArray().Add(s["pin"]!["candidates"]![0]!.DeepClone()));
    }
}
