using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal sealed partial class PeerProtocol
{
    // This optional half-duplex phase follows all text and library receipts.
    internal async Task ExchangeAnswers(AnswerTransfers files)
    {
        var pair = identity.Pair;
        for (int i = 0; ; i++)
        {
            var query = await Next();
            if (Number(query[0]) == 32) { Expect(query, new object[] { 32 }); break; }
            Check(i < 8 && query.Length == 5 && Number(query[0]) == 30);
            var request = Hash(Pack(query));
            int kind = checked((int)Number(query[3]));
            _ = AnswerTransfers.Limit(kind);
            var result = files.Offer(pair, Hex(Bytes(query[1])), Hex(Bytes(query[2])), Hex(Bytes(query[4])), kind);
            if (result is not { } offer || !files.Allowed(pair, offer.Item1)) { await Send(31); continue; }
            var (owner, blob) = offer;
            byte[] digest = Convert.FromHexString(blob.Hash);
            var descriptor = identity.Record(31, request, digest, blob.Size);
            await Send(31, descriptor);
            var edit = Hash(Pack(descriptor));
            var next = await Next();
            bool Allowed() => !token.IsCancellationRequested && files.Allowed(pair, owner);
            if (Number(next[0]) == 11)
            {
                Expect(next, new object[] { 11, edit, digest });
                Check(Allowed());
                await ServeFile(blob, edit, Allowed);
                next = await Next();
            }
            Expect(next, new object[] { 32, edit });
        }
        foreach (var item in files.Page())
        {
            var owner = item.Owner;
            string? result = null;
            try
            {
                if (item.Retired || !files.Allowed(pair, owner)) continue;
                object[] request = [30, Convert.FromHexString(owner.Root), Convert.FromHexString(owner.Wire),
                    item.Kind, Convert.FromHexString(item.Slot)];
                await Send(request);
                var packet = await Next();
                Expect(packet[0], 31);
                if (packet.Length == 1) continue;
                var signed = ArrayOf(ArrayOf(packet, 2)[1], 2);
                var content = ArrayOf(identity.Verified(signed), 4);
                long length = Number(content[3]);
                Check(length > 0 && length <= AnswerTransfers.Limit(item.Kind));
                var digest = Bytes(content[2]);
                Expect(content, new object[] { 31, Hash(Pack(request)), digest, length });
                var edit = Hash(Pack(signed));
                bool Allowed() => !item.Retired && !token.IsCancellationRequested && files.Allowed(pair, owner);
                if (!Allowed()) { await Send(32, edit); continue; }
                result = files.Reuse(item, Hex(digest), length);
                if (result != null)
                {
                    await Send(32, edit);
                    continue;
                }
                var tree = new SyncChat(owner.Root, "", [], [], true, [new(Hex(digest), length, "")]);
                var file = (await FetchFiles(tree, edit, true, Allowed)).Blobs!.Single();
                await Send(32, edit);
                if (Allowed()) result = files.Accept(item, file);
                else File.Delete(file.Path);
            }
            finally { item.Done.TrySetResult(result); }
        }
        await Send(32);
    }
}
