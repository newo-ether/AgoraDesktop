using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using RecordMap = System.Collections.Generic.Dictionary<int, string>;

namespace Agora.Execution.Sync;

internal sealed class LibraryExchange(PeerIdentity peer, Stream stream, LibraryGrants grants, byte[] session, CancellationToken token)
{
    private int written, read;
    private Task Send(params object?[] parts)
    {
        var data = Pack(parts);
        return Write(stream, [15, peer.Record(10, peer.RosterId, peer.RemoteId, session, written++, Hash(data)), data], token);
    }
    private async Task<object?[]> Next()
    {
        var f = ArrayOf(await Read(stream, token), 3);
        Expect(f[0], 15);
        var data = Bytes(f[2], -1);
        Expect(peer.Verified(ArrayOf(f[1], 2)), new object[] { 10, peer.RosterId, peer.Id, session, read++, Hash(data) });
        return Decode(data);
    }
    internal async Task Exchange()
    {
        var request = ArrayOf(await Next(), 2);
        Expect(request[0], 0);
        var controls = grants.Controls(peer.Pair);
        await Send(0, controls);
        int actor = string.CompareOrdinal(Hex(peer.Id), Hex(peer.RemoteId!)) < 0 ? 0 : 1;
        var journals = grants.Agree(peer.Pair, actor, controls, ArrayOf(request[1], 4));
        foreach (var j in journals)
        {
            var requestPage = ArrayOf(await Next(), 3);
            Expect(requestPage[..2], new object[] { 9, j.Codec.Scope });
            await grants.Guarded(j, () =>
            {
                j.Reoffer(ArrayOf(requestPage[2]));
                return Send(9, j.Codec.Scope, j.RepairRequests());
            });
        }
        foreach (var j in journals) await Receive(j);
        foreach (var j in journals) await Offer(j);
    }

    private async Task Offer(LibraryJournal j)
    {
        var c = j.Codec;
        var page = grants.Guarded(j, () => { j.Scan(); return j.Page(); });
        int budget = Limit;
        foreach (var row in page)
        {
            if (budget <= 0) break;
            var data = j.Data(row);
            var rev = Hash(data);
            var key = c.Key(row.Id);
            var refs = c.Refs(row.State);
            await grants.Guarded(j, () =>
            {
                j.Advance(row.Id);
                return Send(1, key, rev, data.Length, row.State.Clock.Cast<object>().ToArray());
            });
            Expect(await Next(), new object[] { 2, key, rev });
            await grants.Guarded(j, () => Send(3, key, rev, data));
            int remaining = 64;
            while (true)
            {
                var f = await Next();
                if (Number(f[0]) == 7) { Expect(f, new object[] { 7, key, rev }); break; }
                if (Number(f[0]) == 6)
                {
                    ArrayOf(f, 7);
                    Expect(f[..4], new object[] { 6, key, peer.Id, rev });
                    Bytes(f[4]);
                    Check(ArrayOf(f[5], 2).Zip(row.State.Clock).All(p => Number(p.First) >= p.Second));
                    Check(Number(f[6]) is 0 or 1);
                    grants.Guarded(j, () => { j.Ack(row.Id, Hex(rev)); return true; });
                    break;
                }
                Check(--remaining >= 0);
                ArrayOf(f, 5);
                Expect(f[..3], new object[] { 4, key, rev });
                string address = refs.Single(r => Same(Pack(LibraryCodec.Ref(r)), Pack(f[3])));
                var content = c.Load(address);
                int offset = checked((int)Number(f[4]));
                Check(offset >= 0 && offset <= content.Length);
                int n = Math.Min(content.Length - offset, 262144);
                if (n > budget) { await Send(7, key, rev); return; }
                budget -= n;
                await grants.Guarded(j, () => Send(5, key, rev, f[3], offset, content[offset..(offset + n)]));
            }
        }
        await Send(8, c.Scope);
    }
    private async Task Receive(LibraryJournal j)
    {
        var c = j.Codec;
        grants.Guarded(j, () => { j.Scan(); return true; });
        int budget = Limit;
        HashSet<string> ids = [];
        while (true)
        {
            var offer = await Next();
            if (Number(offer[0]) == 8) { Expect(offer, new object[] { 8, c.Scope }); return; }
            var key = ArrayOf(offer[1], 2);
            string id = Hex(Bytes(key[1]));
            Check(ids.Add(id) && ids.Count <= 32);
            var rev = Bytes(offer[2]);
            Expect(offer[..3], new object[] { 1, c.Key(id), rev });
            await grants.Guarded(j, () => Send(2, key, rev));
            var f = ArrayOf(await Next(), 4);
            var data = Bytes(f[3], -1);
            Expect(f[..3], new object[] { 3, key, rev });
            Expect(Hash(data), rev);
            var state = c.Parse(id, data);
            Expect(offer, new object[] { 1, key, rev, data.Length, state.Clock.Cast<object>().ToArray() });
            while (c.Refs(state).FirstOrDefault(a => !c.Has(a)) is { } address)
            {
                var descriptor = LibraryCodec.Ref(address);
                int size = (int)descriptor[1];
                string stage = Path.Combine(c.Folder, "partial");
                var binding = Hash(Encode(key, rev, descriptor));
                object?[]? prefix = null;
                if (File.Exists(stage) && new FileInfo(stage).Length <= Limit)
                    try
                    {
                        var stored = ArrayOf(Decode(File.ReadAllBytes(stage)), 3);
                        Bytes(stored[0]); Bytes(stored[1], -1); Bytes(stored[2]);
                        prefix = stored;
                    }
                    catch (InvalidDataException) { /* Partial bytes can be requested again. */ }
                var previous = prefix == null ? [] : Bytes(prefix[1], -1);
                var saved = prefix != null && Same(binding, Bytes(prefix[0])) && Same(Hash(previous), Bytes(prefix[2])) &&
                    previous.Length < size ? previous : Array.Empty<byte>();
                await grants.Guarded(j, () => Send(4, key, rev, descriptor, saved.Length));
                var chunk = await Next();
                if (Number(chunk[0]) == 7) { Expect(chunk, new object[] { 7, key, rev }); return; }
                Expect(ArrayOf(chunk, 6)[..5], new object[] { 5, key, rev, descriptor, saved.Length });
                var block = Bytes(chunk[5], Math.Min(262144, size - saved.Length));
                budget -= block.Length;
                Check(budget >= 0);
                byte[] content = [.. saved, .. block];
                grants.Guarded(j, () =>
                {
                    if (content.Length < size) LibraryCodec.Save(stage, Encode(binding, content, Hash(content)));
                    else
                    {
                        if (File.Exists(stage)) File.Delete(stage);
                        Check(LibraryCodec.Address((int)descriptor[0], content) == address);
                        c.Put((int)descriptor[0], content);
                    }
                    return true;
                });
            }
            token.ThrowIfCancellationRequested();
            LibraryRow row;
            try { row = grants.Guarded(j, () => j.Receive(id, state)); }
            catch (Exception e) when (e is not OperationCanceledException) { await Send(7, key, rev); continue; }
            await grants.Guarded(j, () => Send(6, key, peer.RemoteId, rev, Hash(j.Data(row)),
                row.State.Clock.Cast<object>().ToArray(), row.Phase == 2 ? 1 : 0));
        }
    }
}
