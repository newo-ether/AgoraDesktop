using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal static class TextPayload
{
    private static byte[] Id(string value)
    {
        var result = Convert.FromHexString(value);
        Check(result.Length == 32 && Hex(result) == value);
        return result;
    }

    private static string? OptionalId(object? value) => value is null ? null : Hex(Bytes(value));
    private static byte[]? Parent(string? id) => id is null ? null : Id(id);

    internal static byte[] Serialize(SyncChat chat)
    {
        Check(chat.Runs.Count is > 0 and <= 256 && chat.Messages.Count is > 0 and <= 512);
        var runs = chat.Runs.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r =>
            new object?[] { Id(r.Id), Parent(r.ParentId), r.Status, r.StartedAt, r.EndedAt }).ToArray();
        var messages = chat.Messages.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m =>
            new object?[] { Id(m.Id), Parent(m.ParentId), Id(m.RunId), m.Sequence, m.Role,
                m.Status, m.Timestamp, Utf8.GetBytes(m.Text), m.Model }).ToArray();
        var body = Encode(1, Id(chat.Root), chat.Title, runs, messages);
        Check(body.Length <= 524288);
        return body;
    }

    internal static SyncChat Parse(byte[] body, byte[] root)
    {
        Check(body.Length <= 524288);
        var fields = ArrayOf(Decode(body), 5);
        Expect(fields[0], 1);
        Expect(fields[1], root);
        var title = Str(fields[2]);
        var runs = ArrayOf(fields[3]).Select(item =>
        {
            var r = ArrayOf(item, 5);
            var state = Number(r[2]);
            Check(state is >= 2 and <= 4);
            return new SyncRun(Hex(Bytes(r[0])), OptionalId(r[1]), (int)state, Number(r[3]), Number(r[4]));
        }).ToArray();
        var messages = ArrayOf(fields[4]).Select(item =>
        {
            var m = ArrayOf(item, 9);
            Check(Number(m[4]) <= 2 && Number(m[5]) is >= 4 and <= 6);
            return new SyncMessage(Hex(Bytes(m[0])), OptionalId(m[1]), Hex(Bytes(m[2])), Number(m[3]),
                (int)Number(m[4]), (int)Number(m[5]), Number(m[6]), Utf8.GetString(Bytes(m[7], -1)),
                m[8] is null ? null : Str(m[8]));
        }).ToArray();
        Check(Utf8.GetByteCount(title) + messages.Sum(m => Utf8.GetByteCount(m.Text) +
            Utf8.GetByteCount(m.Model ?? "")) <= 384 * 1024);
        Check(runs.DistinctBy(r => r.Id).Count() == runs.Length);
        var graph = new HistoryReplica(Hex(root), messages.Select(m =>
            new HistoryNode(m.Id, m.ParentId, Hex(Hash(Utf8.GetBytes(m.Text))))));
        Check(graph.Project().Visible.Count == messages.Length);
        var chat = new SyncChat(Hex(root), title, runs, messages);
        Expect(Serialize(chat), body);
        return chat;
    }
}
