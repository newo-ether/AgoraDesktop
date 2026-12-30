using Agora.Runtime.Sync;
using Agora.Runtime;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.Json;
using AnswerBinding = Agora.Storage.SqliteConversationStore.AnswerBinding;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncDetails;
using static Agora.Storage.SyncFamilyRows;
using static Agora.Storage.SyncHistoryEdits;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMediaFiles;
using static Agora.Storage.SyncMediaRows;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncRootRows;
using static Agora.Storage.SyncWireFacts;

namespace Agora.Storage;

internal sealed class SyncImports(
    ConversationWriter session,
    SyncMetadataRows metadata,
    SyncCapture capture,
    SyncStateQueries queries)
{
    // Only an authenticated, locally authorized peer can reach this entry point.
    // The transaction never enters a live run, restores a queue or invokes a tool.
    internal bool ApplySync(string pair, SyncChat chat, bool allowPendingMedia = false)
    {
        CheckSyncId(pair);
        ArgumentNullException.ThrowIfNull(chat);
        if (chat.Runs.Count > 4096 || chat.Messages.Count > 8192 || chat.Blobs?.Count > 1024)
            throw new InvalidDataException("The incoming chat is too large.");
        chat = chat with { Runs = chat.Runs.ToArray(), Messages = chat.Messages.ToArray(), Blobs = chat.Blobs?.ToArray() };
        ValidateSyncChat(chat);
        if (!queries.CanSyncRoot(pair, chat.Root)) throw new InvalidDataException("Sync relationship is not active.");
        var target = chat.Full ? RelinkTarget(pair, chat.Root) : null;
        if (chat.Full && !CanReceiveFull(pair, chat.Root))
            throw new InvalidOperationException("Enable full history on this device first.");
        var media = capture.PrepareSyncMedia(pair, chat.Root, target?.Id, target != null, allowPendingMedia);
        using var files = new IncomingFiles(media, chat);
        files.Prepare();

        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            if (!CanSyncRoot(tx, pair, chat.Root)) throw new InvalidDataException("Sync relationship is not active.");
            string? id = ReadImportOwner(tx, pair, chat.Root);
            if (id == null && chat.Full && SyncBindings.RelinkTarget(tx, pair, chat.Root) != target)
                throw new InvalidDataException("Sync relationship changed during transfer.");
            if (id == null && target != null)
            {
                id = target.Id;
                metadata.AdoptGrant(tx, pair, chat.Root, target);
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var entry = id == null ? null : LookupSync(tx, pair, chat.Root);
            var existing = id is null || entry is { Empty: true } or { Eviction: 2 }
                ? null : capture.CaptureSync(tx, chat.Root, id, media);
            if (existing != null && target is { Active: false })
            {
                var present = chat.Runs.Select(r => r.Id).ToHashSet();
                if (existing.Runs.Any(r => !present.Contains(r.Id)) ||
                    JsonSerializer.Serialize(existing.Members ?? []) != JsonSerializer.Serialize(chat.Members ?? []))
                    throw new SyncUnavailableException("Share this conversation here too to include offline changes.");
            }
            if (existing is { Full: false } && chat.Full)
                throw new InvalidOperationException("Enable full history on this device first.");
            if (id is null)
            {
                // Local identifiers and model choice never come from the wire.
                id = Guid.NewGuid().ToString("N");
                InsertConversation(tx, new StoredConversation(id, chat.Title, null, now, now));
                metadata.GrantSync(tx, pair, chat.Root, id, publisher: false);
                if (chat.Full) Execute(tx, "INSERT INTO sync_full(root) VALUES($r)", ("$r", chat.Root));
            }

            var owners = MergeFamily(tx, chat, existing, id, now, out bool familyChanged);
            var known = ReadBindings(tx, chat.Root);
            var hidden = HiddenHistory(tx, chat, existing, known, allowPendingMedia, entry?.State.Removed ?? []);
            var plan = new SyncImportPlan(chat, existing, hidden, allowPendingMedia);
            var oldRows = plan.OldRows;
            var newRuns = plan.NewRuns;
            var newRows = plan.NewRows;
            var enriched = plan.Enriched;
            var upgrades = plan.Upgrades;
            var local = known.ToDictionary(kv => kv.Value.Portable, kv => kv.Key.Local);
            string? Parent(string? parent) => parent is null ? null : local[parent];
            foreach (var portable in newRuns.Select(r => r.Id).Concat(newRows.Select(m => m.Id)))
            {
                if (local.GetValueOrDefault(portable) == "retired:" + portable)
                {
                    local[portable] = Guid.NewGuid().ToString("N");
                    continue;
                }
                if (ScalarLong(tx, "SELECT count(*) FROM sync_nodes WHERE portable=$p", ("$p", portable)) > 0)
                    throw new InvalidDataException("A shared identity belongs to a different graph.");
                local.Add(portable, Guid.NewGuid().ToString("N"));
            }
            foreach (var run in newRuns) local[run.Id] = "peer_" + local[run.Id];
            var mapped = plan.Project(local, files.Resolve);
            var messages = plan.Messages;
            files.Validate();
            bool repaired = false;
            if (allowPendingMedia && files.CanRepair)
                foreach (var (key, body) in mapped)
                    if (oldRows.ContainsKey(key) && !enriched.ContainsKey(key) &&
                        MediaReferences(messages[key].Detail).Count > 0)
                        repaired |= RepairSyncMedia(tx, owners[messages[key].RunId], local[key], body, files);
            if (chat.Snapshots != null)
                foreach (var (key, frozen) in chat.Snapshots)
                {
                    if (hidden.Contains(key) || !oldRows.ContainsKey(key)) continue;
                    if (existing?.Snapshots?.GetValueOrDefault(key) is string prior)
                    {
                        if (prior != frozen) throw new InvalidDataException("Changed frozen Plan.");
                        continue;
                    }
                    if (Execute(tx, "UPDATE messages SET payload=json_set(payload,'$.planSnapshotJson',$f) WHERE id=$id",
                            ("$f", frozen), ("$id", local[key])) != 1) throw new InvalidDataException();
                    familyChanged = true;
                }
            if (!familyChanged && !repaired && newRuns.Length == 0 && newRows.Length == 0 && enriched.Count == 0)
            {
                SaveSizes(tx, chat, hidden);
                tx.Commit();
                return target != null;
            }

            void BindIncoming(int kind, string key, byte[] digest)
            {
                if (!known.TryGetValue((kind, "retired:" + key), out var prior))
                {
                    AddBinding(tx, chat.Root, owners[kind == 0 ? key : messages[key].RunId], kind, local[key], key, digest);
                    return;
                }
                if (Execute(tx, """
                    UPDATE sync_nodes SET local_id=$id WHERE root=$r AND portable=$p AND local_id='retired:' || portable
                    """, ("$id", local[key]), ("$r", chat.Root), ("$p", key)) != 1)
                    throw new InvalidDataException("Missing retired sync identity.");
                if (kind == 1 && !digest.AsSpan().SequenceEqual(prior.Commitment))
                    UpgradeDetail(tx, messages[key] with { Detail = null }, null);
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
                InsertRun(tx, new StoredRun(local[run.Id], owners[run.Id], Parent(run.ParentId), status, 0,
                    run.StartedAt, run.EndedAt, endedAt: run.EndedAt, endReason: reason));
                BindIncoming(0, run.Id, Commitment(run));
            }
            var remoteIds = oldRows.Keys.Concat(newRows.Select(row => row.Id)).ToDictionary(key => local[key]);
            var exported = new OutgoingFiles(media);
            foreach (var row in newRows.Concat(enriched.Values))
            {
                var body = mapped.GetValueOrDefault(row.Id) ?? new JsonObject();
                body.Remove("kind");
                if (row.Role != 0 && body["consumedAtPass"] != null)
                    throw new InvalidDataException("Invalid consumed message marker.");
                int? pass = row.Role == 0 && !local[row.Id].StartsWith("result_", StringComparison.Ordinal)
                    ? checked((int)(body["consumedAtPass"]?.GetValue<long>() ?? 0)) : null;
                body.Remove("consumedAtPass");
                if (upgrades.ContainsKey(row.Id))
                    body = EnrichLocalTrace(tx, owners[row.RunId], local[row.Id], body);
                else if (row.Detail != null || row.Role == 2) body["syncHistory"] = true;
                if (body["attachmentMeta"] is JsonObject meta) body["attachmentMeta"] = meta.ToJsonString();
                if ((chat.Snapshots?.GetValueOrDefault(row.Id) ?? existing?.Snapshots?.GetValueOrDefault(row.Id)) is string snapshot)
                    body["planSnapshotJson"] = snapshot;
                body["text"] = row.Text;
                var payload = new JsonObjectPayload(body.ToJsonString());
                var message = new StoredMessage(local[row.Id], owners[row.RunId], Parent(row.ParentId), local[row.RunId],
                    row.Sequence, (StoredMessageRole)row.Role, (StoredMessageStatus)row.Status,
                    row.Timestamp, row.Model, consumedAtPass: pass, payload: payload);
                if (enriched.ContainsKey(row.Id))
                {
                    if (Execute(tx, """
                        UPDATE messages SET payload=CASE WHEN $upgrade THEN $payload ELSE json_patch(payload,$payload) END,
                            consumed_at_pass=$pass
                        WHERE id=$id AND conversation_id=$c
                        """, ("$payload", payload.Json), ("$pass", pass), ("$id", message.Id),
                        ("$upgrade", upgrades.ContainsKey(row.Id)), ("$c", owners[row.RunId])) != 1)
                        throw new InvalidDataException("Missing history to enrich.");
                }
                else
                {
                    InsertMessage(tx, message);
                    BindIncoming(1, row.Id, Commitment(row));
                }
                string? projection = row.Detail == null ? null :
                    ExportDetail(message, key => remoteIds.GetValueOrDefault(key), exported.Map, allowPendingMedia);
                if (upgrades.ContainsKey(row.Id)) UpgradeDetail(tx, row, projection);
                else if (row.Detail != null) RememberDetail(tx, row.Id, row.Detail, projection, row.Text);
            }
            SaveSizes(tx, chat, hidden);

            FillImportedSelections(tx, id, owners, local, plan);

            Execute(tx, "UPDATE sync_states SET eviction=0,empty=0 WHERE root=$r", ("$r", chat.Root));
            Execute(tx, """
                UPDATE conversations SET last_updated=CASE WHEN $append THEN max(last_updated,$now) ELSE last_updated END,
                    data_changed_at=max(data_changed_at,$now) WHERE id=$c
                """, ("$append", newRows.Length > 0), ("$now", now), ("$c", id));
            session.CommitChange(tx, id);
            files.Published(recentMedia, chat.Root);
            return true;
        }
    }

    private void FillImportedSelections(SqliteTransaction tx, string id, IReadOnlyDictionary<string, string> owners,
        IReadOnlyDictionary<string, string> local, SyncImportPlan plan)
    {
        var existing = plan.Existing;
        var chat = plan.Chat;
        var oldRows = plan.OldRows;
        var newRows = plan.NewRows;

        // Never take the cursor from a local sibling. Even an implicit selection
        // on an older graph gets priority over the first deterministic remote edge.
        foreach (var (table, old, incoming) in plan.SelectBranches(local))
        {
            var target = existing?.Runs.ToDictionary(r => r.Id, _ => id) ?? [];
            if (existing != null)
            {
                var priorIds = ReadMembers(tx, chat.Root).ToDictionary(x => x.Value.Member, x => x.Key);
                foreach (var member in existing.Members ?? [])
                    foreach (var run in member.Runs) target[run] = priorIds[member.Id];
            }
            foreach (var (run, owner) in owners) target[run] = owner;
            var destinations = table == SelectionKind.Run
                ? target.Where(k => local.ContainsKey(k.Key)).ToDictionary(k => local[k.Key], k => k.Value)
                : oldRows.Values.Concat(newRows).ToDictionary(m => local[m.Id], m => target[m.RunId]);
            foreach (var group in old.Concat(incoming).GroupBy(e => destinations[e.ChildId]))
            {
                var selected = ReadSelections(tx, table, group.Key).Select(s => s.ParentId).ToHashSet();
                foreach (var edge in group)
                    if (selected.Add(edge.ParentId)) WriteSelection(tx, table, group.Key, edge);
            }
        }
    }

    private string? ReadImportOwner(SqliteTransaction tx, string pair, string root)
    {
        using var lookup = Command(tx, "SELECT pair,conversation_id FROM sync_roots WHERE root=$root",
            ("$root", root));
        using var reader = lookup.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetString(0) != pair || reader.IsDBNull(1))
            throw new InvalidDataException("This sync relationship is closed or belongs to another pair.");
        return reader.GetString(1);
    }

    internal bool CanReceiveFull(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            if (!CanSyncRoot(tx, pair, root)) return false;
            using var cmd = Command(tx, """
                SELECT pair,conversation_id,EXISTS(SELECT 1 FROM sync_full WHERE root=$r)
                FROM sync_roots WHERE root=$r
                """, ("$r", root));
            using var reader = cmd.ExecuteReader();
            if (reader.Read()) return reader.GetString(0) == pair && !reader.IsDBNull(1) && reader.GetBoolean(2);
            reader.Close();
            if (root.StartsWith(Renewal, StringComparison.Ordinal))
            {
                try { SyncBindings.RelinkTarget(tx, pair, root); }
                catch (InvalidDataException) { return false; }
            }
            return true;
        }
    }

    // Resolve the exact active message, never a peer-supplied path or an entire history snapshot.
    internal AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null, bool userVideo = false)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            const string query = """
                SELECT n.root,n.portable,n.local_id,m.conversation_id,
                    CASE WHEN m.run_id GLOB 'peer_*' THEN 1
                         WHEN $role=0 AND json_extract(m.payload,'$.syncHistory')=1 THEN 1 ELSE 0 END
                FROM sync_nodes n JOIN messages m ON m.id=n.local_id
                JOIN sync_roots r ON r.root=n.root JOIN sync_full f ON f.root=r.root
                JOIN sync_states s ON s.root=r.root
                WHERE r.pair=$pair AND r.conversation_id IS NOT NULL AND s.paused=0 AND s.eviction=0
                AND s.empty=0 AND m.role=$role AND n.kind=1 AND
                """;
            using var cmd = root == null
                ? Command(tx, query + " n.local_id=$id AND n.root IN (SELECT root FROM sync_roots WHERE pair=$pair)",
                    ("$pair", pair), ("$id", message))
                : Command(tx, query + " n.portable=$id AND n.root=$r", ("$pair", pair), ("$id", message), ("$r", root));
            cmd.Parameters.AddWithValue("$role", userVideo ? 0 : 1);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var result = new AnswerBinding(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(4), userVideo);
            reader.Close();
            return CanSyncRoot(tx, pair, result.Root) ? result : null;
        }
    }

    private readonly PublishedSyncMedia recentMedia = new();

    internal string? RecentMedia(string root, string digest)
    {
        lock (session.Gate) return recentMedia.Find(root, digest);
    }

    private PriorGrant? RelinkTarget(string pair, string incoming)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            return SyncBindings.RelinkTarget(tx, pair, incoming);
        }
    }
}
