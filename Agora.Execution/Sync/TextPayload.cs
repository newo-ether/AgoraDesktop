using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal static class TextPayload
{
    internal static byte[] Id(string value)
    {
        var result = Convert.FromHexString(value);
        Check(result.Length == 32 && Hex(result) == value);
        return result;
    }

    private static string? OptionalId(object? value) => value is null ? null : Hex(Bytes(value));
    private static byte[]? Parent(string? id) => id is null ? null : Id(id);

    internal static byte[] Serialize(SyncChat chat)
    {
        Check(chat.Runs.Count > 0 && chat.Runs.Count <= (chat.Full ? 4096 : 256) &&
            chat.Messages.Count > 0 && chat.Messages.Count <= (chat.Full ? 8192 : 512));
        var files = chat.Blobs ?? [];
        Check(files.Count <= 1024 && files.All(f => f.Size is >= 0 and <= 134217728) &&
            files.Sum(f => f.Size) <= 536870912 && files.DistinctBy(f => f.Hash).Count() == files.Count);
        Check(chat.Full || (files.Count == 0 && chat.Messages.All(m => m.Detail == null)));
        Check(Utf8.GetByteCount(chat.Title) + chat.Messages.Sum(m => (long)Utf8.GetByteCount(m.Text) +
            Utf8.GetByteCount(m.Model ?? "") + Utf8.GetByteCount(m.Detail ?? "")) <=
            (chat.Full ? 12 * 1024 * 1024 : 384 * 1024));
        var runs = chat.Runs.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r =>
            new object?[] { Id(r.Id), Parent(r.ParentId), r.Status, r.StartedAt, r.EndedAt }).ToArray();
        var messages = chat.Messages.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m =>
            new object?[] { Id(m.Id), Parent(m.ParentId), Id(m.RunId), m.Sequence, m.Role,
                m.Status, m.Timestamp, Utf8.GetBytes(m.Text), m.Model }
                .Concat(chat.Full ? new object?[] { m.Detail is null ? null : Utf8.GetBytes(m.Detail) } : [])
                .ToArray()).ToArray();
        if (chat.Full)
        {
            var manifest = files.OrderBy(f => f.Hash, StringComparer.Ordinal)
                .Select(f => new object[] { Id(f.Hash), f.Size }).ToArray();
            return Pack(new object[] { 2, Id(chat.Root), chat.Title, runs, messages, manifest }, tree: true);
        }
        var body = Encode(1, Id(chat.Root), chat.Title, runs, messages);
        Check(body.Length <= 524288);
        return body;
    }

    internal static SyncChat Parse(byte[] body, byte[] root, bool full = false)
    {
        Check(body.Length <= (full ? TreeLimit : 524288));
        var fields = ArrayOf(Decode(body, full), full ? 6 : 5);
        Expect(fields[0], full ? 2 : 1);
        Expect(fields[1], root);
        var title = Str(fields[2]);
        var runs = ArrayOf(fields[3]).Select(ParseRun).ToArray();
        var messages = ArrayOf(fields[4]).Select(item => ParseMessage(item, full)).ToArray();
        var blobs = full ? ArrayOf(fields[5]).Select(item =>
        {
            var entry = ArrayOf(item, 2);
            return new SyncBlob(Hex(Bytes(entry[0])), Number(entry[1]), "");
        }).ToArray() : null;
        Check(runs.DistinctBy(r => r.Id).Count() == runs.Length);
        var graph = new HistoryReplica(Hex(root), messages.Select(m =>
            new HistoryNode(m.Id, m.ParentId, Hex(Hash(Utf8.GetBytes(m.Text))))));
        Check(graph.Project().Visible.Count == messages.Length);
        var chat = new SyncChat(Hex(root), title, runs, messages, full, blobs);
        Check(Same(Serialize(chat), body));
        return chat;
    }

    internal static SyncRun ParseRun(object? item)
    {
        var r = ArrayOf(item, 5);
        var state = Number(r[2]);
        Check(state is >= 2 and <= 4);
        return new SyncRun(Hex(Bytes(r[0])), OptionalId(r[1]), (int)state, Number(r[3]), Number(r[4]));
    }

    internal static SyncMessage ParseMessage(object? item, bool full)
    {
        var m = ArrayOf(item, full ? 10 : 9);
        Check(Number(m[4]) <= 2 && Number(m[5]) is >= 4 and <= 6);
        return new SyncMessage(Hex(Bytes(m[0])), OptionalId(m[1]), Hex(Bytes(m[2])), Number(m[3]),
            (int)Number(m[4]), (int)Number(m[5]), Number(m[6]), Utf8.GetString(Bytes(m[7], -1)),
            m[8] is null ? null : Str(m[8]), !full || m[9] is null ? null : Utf8.GetString(Bytes(m[9], -1)));
    }
}
