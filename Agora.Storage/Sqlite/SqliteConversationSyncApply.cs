using Agora.Runtime;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Only an authenticated, locally authorized peer can reach this entry point.
    // The transaction never enters a live run, restores a queue or invokes a tool.
    public bool ApplySync(string pair, SyncChat chat)
    {
        CheckSyncId(pair);
        ArgumentNullException.ThrowIfNull(chat);
        if (chat.Runs.Count > 256 || chat.Messages.Count > 512)
            throw new InvalidDataException("The incoming text chat is too large.");
        chat = chat with { Runs = chat.Runs.ToArray(), Messages = chat.Messages.ToArray() };
        ValidateSyncChat(chat);

        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            string? id = null;
            using (var lookup = Command(tx, "SELECT pair,conversation_id FROM sync_roots WHERE root=$root",
                       ("$root", chat.Root)))
            using (var reader = lookup.ExecuteReader())
            {
                if (reader.Read())
                {
                    if (reader.GetString(0) != pair || reader.IsDBNull(1))
                        throw new InvalidDataException("This sync relationship is closed or belongs to another pair.");
                    id = reader.GetString(1);
                }
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var existing = id is null ? null : CaptureText(tx, chat.Root, id);
            if (id is null)
            {
                // Local identifiers and model choice never come from the wire.
                id = Guid.NewGuid().ToString("N");
                InsertConversation(tx, new StoredConversation(id, chat.Title, null, now, now));
                GrantSync(tx, pair, chat.Root, id);
            }

            var oldRuns = existing?.Runs.ToDictionary(r => r.Id) ?? [];
            var oldRows = existing?.Messages.ToDictionary(m => m.Id) ?? [];
            foreach (var run in chat.Runs)
                if (oldRuns.TryGetValue(run.Id, out var previous) && run != previous)
                    throw new InvalidDataException("A shared generation changed.");
            foreach (var row in chat.Messages)
            {
                if (oldRows.TryGetValue(row.Id, out var previous) ? row != previous : oldRuns.ContainsKey(row.RunId))
                    throw new InvalidDataException("A shared message conflicts with immutable history.");
            }
            var newRuns = chat.Runs.Where(r => !oldRuns.ContainsKey(r.Id)).ToArray();
            var newRows = chat.Messages.Where(m => !oldRows.ContainsKey(m.Id)).ToArray();
            if (newRuns.Length == 0 && newRows.Length == 0)
            {
                tx.Commit();
                return false;
            }
            if (existing is not null)
                ValidateSyncChat(new(chat.Root, existing.Title, existing.Runs.Concat(newRuns).ToArray(),
                    existing.Messages.Concat(newRows).ToArray()));

            var local = ReadBindings(tx, chat.Root).ToDictionary(kv => kv.Value.Portable, kv => kv.Key.Local);
            string? Parent(string? parent) => parent is null ? null : local[parent];
            foreach (var portable in newRuns.Select(r => r.Id).Concat(newRows.Select(m => m.Id)))
            {
                if (ScalarLong(tx, "SELECT count(*) FROM sync_nodes WHERE portable=$p", ("$p", portable)) > 0)
                    throw new InvalidDataException("A shared identity belongs to a different graph.");
                local.Add(portable, Guid.NewGuid().ToString("N"));
            }

            foreach (var run in newRuns)
            {
                var status = (RunStatus)run.Status;
                RunEndReason reason = status switch
                {
                    RunStatus.Completed => RunEndReason.ModelCompleted,
                    RunStatus.Stopped => RunEndReason.UserStopped,
                    RunStatus.Failed => RunEndReason.ProviderError,
                    _ => throw new InvalidDataException("Shared generations must be terminal.")
                };
                InsertRun(tx, new StoredRun(local[run.Id], id, Parent(run.ParentId), status, 0,
                    run.StartedAt, run.EndedAt, endedAt: run.EndedAt, endReason: reason));
                AddBinding(tx, chat.Root, id, 0, local[run.Id], run.Id, Commitment(run));
            }
            foreach (var row in newRows)
            {
                var payload = new JsonObjectPayload(JsonSerializer.Serialize(new { text = row.Text }));
                InsertMessage(tx, new StoredMessage(local[row.Id], id, Parent(row.ParentId), local[row.RunId],
                    row.Sequence, (StoredMessageRole)row.Role, (StoredMessageStatus)row.Status,
                    row.Timestamp, row.Model, consumedAtPass: row.Role == 0 ? 0 : null, payload: payload));
                AddBinding(tx, chat.Root, id, 1, local[row.Id], row.Id, Commitment(row));
            }

            // Never take the cursor from a local sibling. Even an implicit selection
            // on an older graph gets priority over the first deterministic remote edge.
            void FillGaps(string table, IEnumerable<BranchSelection> old, IEnumerable<BranchSelection> incoming)
            {
                var selected = ReadSelections(tx, table, id).Select(s => s.ParentId).ToHashSet();
                foreach (var edge in old.Concat(incoming))
                    if (selected.Add(edge.ParentId)) WriteSelection(tx, table, id, edge);
            }
            FillGaps("run_selections",
                oldRuns.Values.OrderBy(r => r.StartedAt).ThenBy(r => local[r.Id], StringComparer.Ordinal)
                    .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])),
                newRuns.OrderBy(r => r.Id, StringComparer.Ordinal)
                    .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])));
            FillGaps("message_selections",
                oldRows.Values.OrderBy(m => m.Timestamp).ThenBy(m => local[m.Id], StringComparer.Ordinal)
                    .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])),
                newRows.OrderBy(m => m.Id, StringComparer.Ordinal)
                    .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])));

            Execute(tx, """
                UPDATE conversations SET last_updated=max(last_updated,$now),
                    data_changed_at=max(data_changed_at,$now) WHERE id=$c
                """, ("$now", now), ("$c", id));
            CommitChange(tx, id);
            return true;
        }
    }

    private static void CheckSyncId(string id)
    {
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected a canonical 32-byte sync identity.");
    }

    private static void ValidateSyncChat(SyncChat chat)
    {
        CheckSyncId(chat.Root);
        if (chat.Runs.Count is < 1 or > 256 || chat.Messages.Count is < 1 or > 512)
            throw new InvalidDataException("Text sync requires 1–256 runs and 1–512 messages.");

        int remaining = 384 * 1024;
        void Count(string text, int limit)
        {
            int size = text is null || text.Length > limit ? limit + 1 : Encoding.UTF8.GetByteCount(text);
            if (size > limit || (remaining -= size) < 0)
                throw new InvalidDataException("Text sync requires at most 384 KiB of text and 4 KiB per title or model.");
        }

        Count(chat.Title, 4096);
        var ids = new HashSet<string>(StringComparer.Ordinal) { chat.Root };
        var runs = new HashSet<string>(StringComparer.Ordinal);
        var messages = new HashSet<(string, long)>();
        const long lastTimestamp = 253402300799999;
        foreach (var run in chat.Runs)
        {
            CheckSyncId(run.Id);
            if (run.ParentId is not null) CheckSyncId(run.ParentId);
            if (!ids.Add(run.Id) || run.Status is < 2 or > 4 || run.StartedAt is < 0 or > lastTimestamp ||
                run.EndedAt is < 0 or > lastTimestamp)
                throw new InvalidDataException("Invalid sync generation.");
            runs.Add(run.Id);
        }
        foreach (var row in chat.Messages)
        {
            CheckSyncId(row.Id);
            if (row.ParentId is not null) CheckSyncId(row.ParentId);
            if (!ids.Add(row.Id) || !runs.Contains(row.RunId) || row.Sequence < 0 ||
                !messages.Add((row.RunId, row.Sequence)) || row.Timestamp is < 0 or > lastTimestamp ||
                row.Role is < 0 or > 2 || row.Status is < 4 or > 6)
                throw new InvalidDataException("Invalid sync message.");
            Count(row.Text, 384 * 1024);
            if (row.Model is not null) Count(row.Model, 4096);
        }
        if (!runs.SetEquals(messages.Select(entry => entry.Item1)))
            throw new InvalidDataException("Each shared generation must include its messages.");

        // Full snapshots must be self-contained. Never load pending, conflicting
        // or cyclic facts into the local graph or guess a missing parent.
        void CheckTree(IEnumerable<HistoryNode> nodes)
        {
            var projection = new HistoryReplica(chat.Root, nodes).Project();
            if (projection.Pending.Count > 0 || projection.Quarantined.Count > 0)
                throw new InvalidDataException("Incomplete or cyclic shared history.");
        }
        CheckTree(chat.Runs.Select(r => new HistoryNode(r.Id, r.ParentId, Convert.ToHexStringLower(Commitment(r)))));
        CheckTree(chat.Messages.Select(m => new HistoryNode(m.Id, m.ParentId, Convert.ToHexStringLower(Commitment(m)))));
    }
}
