using Xunit;
using static Agora.Runtime.Tests.SqliteStorageSchemaTests;

namespace Agora.Runtime.Tests.Sync;

public sealed class SyncRunProbeTests
{
    [Fact]
    public async Task RepeatedInventoryStillChecksTheLiveSlotAndGrant()
    {
        using var lab = new PeerPageLab(3, 2);
        await lab.Page(settle: true);
        var steady = await lab.Page();
        Assert.Equal((6, 6, 0, 0), (steady.Checks, steady.Acks, steady.Exports, steady.Applies));
        var target = lab.Roots[1];
        var pair = lab.Pair;
        var store = lab.Store;
        var access = store.SyncProofs;
        Assert.False(access.GenerationActive(pair, target));
        Assert.Null(access.GenerationActive(new string('e', 64), target));
        Assert.Null(access.GenerationActive(pair, new string('f', 64)));
        var id = store.SyncConversationId(pair, target)!;
        using var writer = Open(lab.PathName);
        Sql(writer, $"""
            INSERT INTO runs(id,conversation_id,status,current_pass,started_at,checkpoint_at,active_slot,payload)
            VALUES('active','{id}',0,0,100,100,1,json_object())
            """);
        Assert.True(access.GenerationActive(pair, target));
        Assert.False(access.GenerationActive(pair, lab.Roots[0]));
        Assert.Null(access.Read(pair, target));
        Assert.All(lab.Roots.Where(r => r != target), r => Assert.Equal(320, access.Read(pair, r)!.Length));
        foreach (bool cached in new[] { false, true })
        {
            var page = await lab.Page(pending: target, replay: cached);
            Assert.Equal((6, 4, 0, 0), (page.Checks, page.Acks, page.Exports, page.Applies));
        }
        Sql(writer, "UPDATE runs SET status=1,stop_at=101 WHERE id='active'");
        Assert.True(access.GenerationActive(pair, target));
        Sql(writer, "UPDATE runs SET status=2,active_slot=NULL,ended_at=101,end_reason=0 WHERE id='active'");
        Assert.False(access.GenerationActive(pair, target));
        store.UnshareSync(pair, id);
        Assert.Null(access.GenerationActive(pair, target));
        Assert.False(store.CanReceiveFull(pair, target));
        var denied = await lab.Page(pending: target, replay: true, revoked: true);
        Assert.Equal((4, 4, 0, 0), (denied.Checks, denied.Acks, denied.Exports, denied.Applies));
    }
}
