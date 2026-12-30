using Agora.Runtime;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.Json;
using static Agora.Storage.BranchMutations;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal sealed class ArchiveTransactions(ConversationWriter session, ConversationCatalog catalog)
{
    internal void CaptureArchiveSnapshot(string destination)
    {
        lock (session.Gate)
        {
            using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString());
            snapshot.Open();
            session.Connection.BackupDatabase(snapshot);
        }
    }

    internal void StageNativeGraph(NativeArchive archive, CancellationToken token = default) => StageNativeGraph(archive, token, null);

    private static JsonElement RewriteNativeRecord(JsonElement value, NativeArchiveMedia? media) => media is null ? value :
        JsonSerializer.SerializeToElement(media.Rewrite(JsonNode.Parse(value.GetRawText())!.AsObject()));

    // Builds and validates an isolated staging database before the destination can be mutated.
    internal void StageNativeGraph(NativeArchive archive, CancellationToken token, NativeArchiveMedia? media,
        Func<string?, string?>? resolvePromptId = null)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            Execute(transaction, "PRAGMA defer_foreign_keys=ON");
            if (ScalarLong(transaction, "SELECT count(*) FROM conversations") != 0) throw new InvalidOperationException("Staging store must be empty.");
            foreach (var (kind, value) in archive.GraphRecords(token))
                if (kind == "conversations")
                {
                    var restored = RewriteNativeRecord(value, media);
                    if (restored.TryGetProperty("subagentResultId", out var receipt) && receipt.ValueKind == JsonValueKind.String)
                    {
                        // Imported history must never silently start a new generation.
                        var saved = JsonNode.Parse(restored.GetRawText())!.AsObject();
                        saved["subagentDeliveredResultId"] = receipt.GetString();
                        restored = JsonSerializer.SerializeToElement(saved);
                    }
                    if (resolvePromptId is not null)
                    {
                        var payload = JsonNode.Parse(restored.GetRawText())!.AsObject();
                        payload["systemPromptId"] = resolvePromptId(NativeGraphCodec.Optional(restored, "systemPromptId"));
                        restored = JsonSerializer.SerializeToElement(payload);
                    }
                    var row = NativeGraphCodec.Conversation(restored);
                    InsertConversation(transaction, row);
                    foreach (var edge in NativeGraphCodec.Selections(value, "selectedBranchesJson")) WriteSelection(transaction, SelectionKind.Message, row.Id, edge);
                    foreach (var edge in NativeGraphCodec.Selections(value, "selectedRunBranchesJson")) WriteSelection(transaction, SelectionKind.Run, row.Id, edge);
                }
                else if (kind == "runs") InsertRun(transaction, NativeGraphCodec.Run(value));
            var legacy = new HashSet<string>(StringComparer.Ordinal);
            var owned = new HashSet<string>(StringComparer.Ordinal);
            long pendingSequence = 0;
            foreach (var (kind, value) in archive.GraphRecords(token))
            {
                if (kind != "messages") continue;
                string conversation = NativeGraphCodec.Required(value, "conversationId");
                bool hasRun = NativeGraphCodec.Optional(value, "runId") is not null;
                bool hasSequence = value.TryGetProperty("runSequence", out var sequence) && sequence.ValueKind != JsonValueKind.Null;
                if (hasRun != hasSequence) throw new InvalidDataException("Archived message ownership is incomplete.");
                if (hasRun)
                {
                    owned.Add(conversation);
                    InsertMessage(transaction, NativeGraphCodec.Message(RewriteNativeRecord(value, media)));
                }
                else
                {
                    legacy.Add(conversation);
                    InsertMessage(transaction, NativeGraphCodec.Message(RewriteNativeRecord(value, media), NativeGraphCodec.LegacyRunId(conversation, "pending", conversation), pendingSequence++));
                }
            }
            if (legacy.Overlaps(owned) || legacy.Any(id => ReadRuns(transaction, id).Count != 0))
                throw new InvalidDataException("Legacy and Run-owned messages cannot be mixed in one conversation.");
            BackfillNativeLegacyRuns(transaction, legacy, token);
            foreach (var (kind, value) in archive.GraphRecords(token))
            {
                if (kind != "loops") continue;
                string id = NativeGraphCodec.Required(value, "conversationId");
                var conversation = ReadConversation(transaction, id) ?? throw new InvalidDataException("Archived Loop has no conversation.");
                var payload = JsonNode.Parse(conversation.Payload.Json)!.AsObject();
                var loops = payload["agoraDesktopArchivedLoops"] as JsonArray ?? new JsonArray();
                var loop = JsonNode.Parse(value.GetRawText())!.AsObject(); loop["active"] = false; loop["nextFireAt"] = 0;
                loops.Add(loop); payload["agoraDesktopArchivedLoops"] = loops;
                Execute(transaction, "UPDATE conversations SET payload=$p WHERE id=$id", ("$p", payload.ToJsonString()), ("$id", id));
            }
            // Imported active work never resumes, and any unclosed model checkpoint stays visibly stopped.
            Execute(transaction, "UPDATE messages SET status=5 WHERE role=1 AND status IN (0,1,2,3)");
            ValidateNativeGraph(transaction);
            transaction.Commit();
        }
    }

    internal void ImportNativeSnapshot(string stagingPath, bool replace, CancellationToken token = default) =>
        ImportNativeSnapshot(stagingPath, replace, token, null);

    internal void ImportNativeSnapshot(string stagingPath, bool replace, CancellationToken token, string? automationState)
    {
        lock (session.Gate)
        {
            using (var attach = session.Connection.CreateCommand())
            { attach.CommandText = "ATTACH DATABASE $path AS archive_source"; attach.Parameters.AddWithValue("$path", stagingPath); attach.ExecuteNonQuery(); }
            try
            {
                using var transaction = session.Connection.BeginTransaction();
                token.ThrowIfCancellationRequested();
                if (ScalarLong(transaction, "SELECT count(*) FROM runs WHERE active_slot=1") != 0)
                    throw new InvalidOperationException("Conversation import requires all generations to be idle.");
                Execute(transaction, "PRAGMA defer_foreign_keys=ON");
                if (replace)
                    foreach (string table in new[] { "message_selections", "run_selections", "messages", "runs", "conversations" }) Execute(transaction, "DELETE FROM " + table);
                Execute(transaction, "CREATE TEMP TABLE archive_new_ids(id TEXT PRIMARY KEY)");
                Execute(transaction, "INSERT INTO archive_new_ids SELECT id FROM archive_source.conversations WHERE id NOT IN (SELECT id FROM main.conversations)");
                // Merge never replaces a partially different graph under an existing identity.
                foreach (string table in new[] { "conversations", "runs", "messages", "message_selections", "run_selections" })
                {
                    string owner = table == "conversations" ? "id" : "conversation_id";
                    Execute(transaction, $"INSERT INTO main.{table} SELECT * FROM archive_source.{table} WHERE {owner} IN (SELECT id FROM archive_new_ids)");
                    token.ThrowIfCancellationRequested();
                }
                ValidateNativeGraph(transaction);
                Execute(transaction, "DROP TABLE archive_new_ids");
                if (automationState is not null) WriteAutomationState(transaction, automationState);
                token.ThrowIfCancellationRequested();
                session.CommitChange(transaction, "");
            }
            finally
            {
                using var detach = session.Connection.CreateCommand(); detach.CommandText = "DETACH DATABASE archive_source"; detach.ExecuteNonQuery();
            }
        }
    }

    internal void WriteNativeConversation(Utf8JsonWriter writer, string conversationId, CancellationToken token = default) =>
        WriteNativeConversation(writer, conversationId, token, null);

    internal void WriteNativeConversation(Utf8JsonWriter writer, string conversationId, CancellationToken token, NativeArchiveMedia? media)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            var conversation = ReadConversation(transaction, conversationId) ?? throw new InvalidOperationException("Conversation disappeared from export snapshot.");
            writer.WriteStartObject(); writer.WritePropertyName("conversations"); writer.WriteStartArray();
            var payload = NativeGraphCodec.ExportConversation(conversation, ReadSelections(transaction, SelectionKind.Message, conversationId),
                ReadSelections(transaction, SelectionKind.Run, conversationId));
            payload.Remove("agoraDesktopArchivedLoops"); (media?.Rewrite(payload) ?? payload).WriteTo(writer); writer.WriteEndArray();
            writer.WritePropertyName("runs"); writer.WriteStartArray();
            foreach (var row in ReadRuns(transaction, conversationId)) { token.ThrowIfCancellationRequested(); NativeGraphCodec.ExportRun(row).WriteTo(writer); }
            writer.WriteEndArray(); writer.WritePropertyName("messages"); writer.WriteStartArray();
            using (var command = Command(transaction, "SELECT id,parent_id,run_id,run_sequence,role,status,timestamp,model_name,consumed_at_pass,payload FROM messages WHERE conversation_id=$c ORDER BY run_id,run_sequence", ("$c", conversationId)))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var row = new StoredMessage(reader.GetString(0), conversationId, Text(reader, 1), reader.GetString(2), reader.GetInt64(3),
                        (StoredMessageRole)reader.GetInt32(4), (StoredMessageStatus)reader.GetInt32(5), reader.GetInt64(6), Text(reader, 7),
                        reader.IsDBNull(8) ? null : reader.GetInt32(8), new JsonObjectPayload(reader.GetString(9)));
                    var message = NativeGraphCodec.ExportMessage(row);
                    (media?.Rewrite(message) ?? message).WriteTo(writer);
                }
            writer.WriteEndArray(); writer.WritePropertyName("loops"); writer.WriteStartArray();
            if (conversation.Payload.Element.TryGetProperty("agoraDesktopArchivedLoops", out var loops))
                foreach (var row in loops.EnumerateArray()) row.WriteTo(writer);
            writer.WriteEndArray(); writer.WriteEndObject(); transaction.Commit();
        }
    }

    internal void SetArchivedLoops(IReadOnlyList<JsonElement> loops)
    {
        lock (session.Gate)
        {
            var conversations = catalog.ReadConversations();
            var byConversation = loops.GroupBy(loop => NativeGraphCodec.Required(loop, "conversationId"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray());
            using var transaction = session.Connection.BeginTransaction();
            foreach (var conversation in conversations)
            {
                var payload = JsonNode.Parse(conversation.Payload.Json)!.AsObject();
                if (byConversation.TryGetValue(conversation.Id, out var rows)) payload["agoraDesktopArchivedLoops"] = JsonSerializer.SerializeToNode(rows);
                else payload.Remove("agoraDesktopArchivedLoops");
                Execute(transaction, "UPDATE conversations SET payload=$payload WHERE id=$id", ("$payload", payload.ToJsonString()), ("$id", conversation.Id));
            }
            transaction.Commit();
        }
    }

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
