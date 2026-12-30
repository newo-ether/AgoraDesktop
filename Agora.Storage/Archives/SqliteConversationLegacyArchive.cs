using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private sealed record LegacyArchiveMessage(string Id, string? Parent, StoredMessageRole Role, StoredMessageStatus Status, long Timestamp)
    {
        public bool Synthetic => Id.StartsWith("tool_", StringComparison.Ordinal) || Id.StartsWith("result_", StringComparison.Ordinal);
        public bool StartsRun => Role == StoredMessageRole.User && !Synthetic;
    }

    // Only compact identity/status headers are retained; message bodies remain in the staging database.
    private void BackfillNativeLegacyRuns(SqliteTransaction transaction, IEnumerable<string> conversations, CancellationToken token)
    {
        foreach (string conversation in conversations)
        {
            var messages = new Dictionary<string, LegacyArchiveMessage>(StringComparer.Ordinal);
            using (var command = Command(transaction, "SELECT id,parent_id,role,status,timestamp FROM messages WHERE conversation_id=$c", ("$c", conversation)))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) messages.Add(reader.GetString(0), new(reader.GetString(0), Text(reader, 1),
                    (StoredMessageRole)reader.GetInt32(2), (StoredMessageStatus)reader.GetInt32(3), reader.GetInt64(4)));
            var children = messages.Values.Where(row => row.Parent is not null).ToLookup(row => row.Parent!, StringComparer.Ordinal);
            var order = Comparer<LegacyArchiveMessage>.Create((a, b) => a.Timestamp != b.Timestamp ? a.Timestamp.CompareTo(b.Timestamp) : StringComparer.Ordinal.Compare(a.Id, b.Id));
            var ready = new PriorityQueue<LegacyArchiveMessage, LegacyArchiveMessage>(order);
            foreach (var row in messages.Values)
            {
                if (row.Parent is not null && !messages.ContainsKey(row.Parent)) throw new InvalidDataException("Legacy message parent is missing.");
                if (row.Parent is null) ready.Enqueue(row, row);
            }
            var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
            var runs = new Dictionary<string, List<LegacyArchiveMessage>>(StringComparer.Ordinal);
            var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
            var boundaries = new Dictionary<string, string?>(StringComparer.Ordinal);
            while (ready.TryDequeue(out var row, out _))
            {
                token.ThrowIfCancellationRequested();
                string? parentRun = row.Parent is null ? null : assignments[row.Parent];
                string run = row.StartsRun ? NativeGraphCodec.LegacyRunId(conversation, "user", row.Id)
                    : parentRun ?? NativeGraphCodec.LegacyRunId(conversation, "orphan", row.Id);
                if (!runs.TryGetValue(run, out var members))
                {
                    runs.Add(run, members = []);
                    parents.Add(run, row.StartsRun ? parentRun : null);
                    boundaries.Add(run, row.StartsRun ? row.Id : null);
                }
                long sequence = members.Count;
                assignments.Add(row.Id, run); members.Add(row);
                Execute(transaction, "UPDATE messages SET run_id=$r,run_sequence=$s,consumed_at_pass=$p WHERE id=$id",
                    ("$r", run), ("$s", sequence), ("$p", row.StartsRun ? 0 : null), ("$id", row.Id));
                foreach (var child in children[row.Id]) ready.Enqueue(child, child);
            }
            if (assignments.Count != messages.Count) throw new InvalidDataException("Legacy message ancestry is cyclic.");
            foreach (var (id, members) in runs)
            {
                bool failed = members.Any(row => row.Role == StoredMessageRole.Error || row.Status == StoredMessageStatus.Error);
                bool interrupted = members.Any(row => row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error));
                bool ambiguous = boundaries[id] is null || members.Where(row => row.Parent is not null && !row.Synthetic)
                    .GroupBy(row => row.Parent, StringComparer.Ordinal).Any(group => group.Count() > 1);
                long start = members.Min(row => row.Timestamp), end = members.Max(row => row.Timestamp);
                InsertRun(transaction, new StoredRun(id, conversation, parents[id], failed ? RunStatus.Failed : interrupted ? RunStatus.Stopped : RunStatus.Completed,
                    0, start, end, endedAt: end, endReason: failed ? RunEndReason.ProviderError : interrupted ? RunEndReason.ProcessRecovered : RunEndReason.ModelCompleted,
                    payload: new JsonObjectPayload("{\"legacyAmbiguous\":" + (ambiguous ? "true" : "false") + "}")));
            }
            var selections = ReadSelections(transaction, SelectionKind.Message, conversation);
            LegacyArchiveMessage? Choose(IEnumerable<LegacyArchiveMessage> source, string? parent)
            {
                var candidates = source.Order(order).ToArray();
                var visible = candidates.Where(row => !row.Synthetic).ToArray();
                if (visible.Length != 0) candidates = visible;
                string? selected = selections.SingleOrDefault(edge => edge.ParentId == parent)?.ChildId;
                return candidates.FirstOrDefault(row => row.Id == selected) ?? candidates.LastOrDefault();
            }
            Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c", ("$c", conversation));
            if (Choose(messages.Values.Where(row => row.Parent is null), null) is { } root)
                WriteSelection(transaction, SelectionKind.Run, conversation, new(null, assignments[root.Id]));
            foreach (var (run, boundary) in boundaries)
            {
                if (boundary is null) continue;
                string cursor = boundary;
                while (Choose(children[cursor], cursor) is { } child)
                {
                    string next = assignments[child.Id];
                    if (next != run) { WriteSelection(transaction, SelectionKind.Run, conversation, new(run, next)); break; }
                    cursor = child.Id;
                }
            }
        }
    }
}
