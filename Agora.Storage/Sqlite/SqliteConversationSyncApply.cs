using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncTraceCompatibility;
using static Agora.Storage.SyncWireFacts;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncHistoryPolicy;
using Agora.Runtime;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Only an authenticated, locally authorized peer can reach this entry point.
    // The transaction never enters a live run, restores a queue or invokes a tool.
    public bool ApplySync(string pair, SyncChat chat, bool allowPendingMedia = false)
    {
        CheckSyncId(pair);
        ArgumentNullException.ThrowIfNull(chat);
        if (chat.Runs.Count > 4096 || chat.Messages.Count > 8192 || chat.Blobs?.Count > 1024)
            throw new InvalidDataException("The incoming chat is too large.");
        chat = chat with { Runs = chat.Runs.ToArray(), Messages = chat.Messages.ToArray(), Blobs = chat.Blobs?.ToArray() };
        ValidateSyncChat(chat);
        if (!CanSyncRoot(pair, chat.Root)) throw new InvalidDataException("Sync relationship is not active.");
        var target = chat.Full ? RelinkTarget(pair, chat.Root) : null;
        if (chat.Full && !CanReceiveFull(pair, chat.Root))
            throw new InvalidOperationException("Enable full history on this device first.");
        var media = PrepareSyncMedia(pair, chat.Root, target?.Id, target != null, allowPendingMedia);
        using var files = new IncomingFiles(media, chat);
        files.Prepare();

        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            if (!CanSyncRoot(tx, pair, chat.Root)) throw new InvalidDataException("Sync relationship is not active.");
            string? id = ReadImportOwner(tx, pair, chat.Root);
            if (id == null && chat.Full && RelinkTarget(tx, pair, chat.Root) != target)
                throw new InvalidDataException("Sync relationship changed during transfer.");
            if (id == null && target != null)
            {
                id = target.Id;
                AdoptGrant(tx, pair, chat.Root, target);
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var entry = id == null ? null : LookupSync(tx, pair, chat.Root);
            var existing = id is null || entry is { Empty: true } or { Eviction: 2 }
                ? null : CaptureSync(tx, chat.Root, id, media);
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
                GrantSync(tx, pair, chat.Root, id, publisher: false);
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
            CommitChange(tx, id);
            files.Published(this, chat.Root);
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

    public bool CanReceiveFull(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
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
                try { RelinkTarget(tx, pair, root); }
                catch (InvalidDataException) { return false; }
            }
            return true;
        }
    }

    private Dictionary<string, (string Wire, byte[] Seal)> ReadDetails(SqliteTransaction tx, string root, string member, string runIds)
    {
        using var cmd = Command(tx, """
            SELECT d.portable,d.wire,d.commitment FROM sync_details d
            JOIN sync_nodes n ON n.portable=d.portable
            JOIN messages m ON m.id=n.local_id
            WHERE n.root=$r AND n.kind=1 AND m.conversation_id=$member
                AND m.run_id IN (SELECT value FROM json_each($runs))
            """, ("$r", root), ("$member", member), ("$runs", runIds));
        using var reader = cmd.ExecuteReader();
        var details = new Dictionary<string, (string, byte[])>(StringComparer.Ordinal);
        while (reader.Read()) details.Add(reader.GetString(0), (reader.GetString(1), (byte[])reader[2]));
        return details;
    }

    // Keep the original validated representation, including the other encoder's JSON
    // escaping. Only reuse it while the local projection still matches the seal.
    private void RememberDetail(SqliteTransaction tx, string portable, string wire, string? local, string text) =>
        Execute(tx, "INSERT INTO sync_details(portable,wire,commitment) VALUES($p,$w,$c)",
            ("$p", portable), ("$w", wire),
            ("$c", HasTracePlaceholder(text, local) ? TraceSeal(text, local) : Commitment(local)));

    private void UpgradeDetail(SqliteTransaction tx, SyncMessage row, string? local)
    {
        // Preserve only the previous commitment. The original masked message
        // may still be in flight after a revision or deletion erased its wire.
        var digest = Commitment(row);
        Execute(tx, """
            INSERT OR IGNORE INTO sync_prior_facts(portable,commitment)
            SELECT portable,commitment FROM sync_nodes WHERE portable=$p AND commitment<>$c
            """, ("$p", row.Id), ("$c", digest));
        Execute(tx, "UPDATE sync_nodes SET commitment=$c WHERE portable=$p",
            ("$c", digest), ("$p", row.Id));
        if (row.Detail is null) return;
        Execute(tx, """
            INSERT INTO sync_details(portable,wire,commitment) VALUES($p,$w,$c)
            ON CONFLICT(portable) DO UPDATE SET wire=excluded.wire,commitment=excluded.commitment
            """, ("$p", row.Id), ("$w", row.Detail),
            ("$c", HasTracePlaceholder(row.Text, local) ? TraceSeal(row.Text, local) : Commitment(local)));
    }

    // A removed or replaced branch keeps its opaque binding to block resurrection,
    // but no longer needs a second copy of the deleted message's private content.
    private void EraseStaleSyncDetails(SqliteTransaction tx, string conversationId, string? replaced = null) =>
        Execute(tx, """
            DELETE FROM sync_details WHERE portable IN (
                SELECT n.portable FROM sync_roots r JOIN sync_nodes n ON n.root=r.root
                WHERE r.conversation_id=$id AND n.kind=1 AND (n.local_id=$old OR
                    NOT EXISTS (SELECT 1 FROM messages WHERE id=n.local_id AND conversation_id=$id)))
            """, ("$id", conversationId), ("$old", replaced));

    private bool UsePublishedTrace(SqliteTransaction tx, StoredMessage row, bool call, ref SyncMessage fact,
        ref string? detail, byte[] commitment, (string Wire, byte[] Seal) saved, bool allowUpgrade)
    {
        var raw = fact with { Detail = detail };
        var baseline = PriorDetail(saved.Wire) == saved.Wire ? PriorDetail(detail) : detail;
        if (!MatchesTrace(tx, row, call, ref fact, baseline, commitment, saved.Seal)) return false;
        if (allowUpgrade && (fact.Text != raw.Text || saved.Wire != detail) &&
            CanEnrichTrace(fact with { Detail = saved.Wire }, raw, call))
        {
            UpgradeDetail(tx, raw, detail);
            fact = raw with { Detail = null };
        }
        else detail = allowUpgrade ? saved.Wire : PriorDetail(saved.Wire);
        return true;
    }

    // Patching an array with SQLite json_patch would replace every segment,
    // stripping local-only metadata even from untouched fields. Keep that data
    // local and only overlay verified fields at their exact original index.
    private JsonObject EnrichLocalTrace(SqliteTransaction tx, string id, string local, JsonObject projected)
    {
        using var cmd = Command(tx, "SELECT payload FROM messages WHERE conversation_id=$c AND id=$id",
            ("$c", id), ("$id", local));
        if (cmd.ExecuteScalar() is not string json) throw new InvalidDataException("Missing trace to enrich.");
        var original = JsonNode.Parse(json)!.AsObject();
        bool embedded = original["attachmentMeta"] is JsonValue && projected["attachmentMeta"] != null;
        bool legacy = original["segments"] == null && original["toolCallJson"] is JsonValue && projected["segments"] != null;
        if (embedded) original["attachmentMeta"] = JsonNode.Parse(original["attachmentMeta"]!.GetValue<string>());
        if (legacy) original["segments"] = JsonNode.Parse(original["toolCallJson"]!.GetValue<string>());
        Merge(original, projected);
        if (embedded) original["attachmentMeta"] = original["attachmentMeta"]?.ToJsonString();
        if (legacy)
        {
            original["toolCallJson"] = original["segments"]?.ToJsonString();
            original.Remove("segments");
        }
        return original;

        static void Merge(JsonObject target, JsonObject fields)
        {
            foreach (var (key, value) in fields)
            {
                if (target[key] is JsonObject obj && value is JsonObject source) Merge(obj, source);
                else if (target[key] is JsonArray array && value is JsonArray incoming && array.Count == incoming.Count)
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonObject item && incoming[i] is JsonObject next) Merge(item, next);
                        else array[i] = incoming[i]?.DeepClone();
                    }
                else target[key] = value?.DeepClone();
            }
        }
    }

    // Local only. Pin the unfiltered values so a later change from one sensitive
    // value to another cannot be mistaken for the same old placeholder.
    private static byte[] TraceSeal(string text, string? detail) => Commitment(new { Trace = 1, text, detail });

    private bool MatchesTrace(SqliteTransaction tx, StoredMessage row, bool hasResult, ref SyncMessage fact,
        string? detail, byte[] published, byte[] saved)
    {
        bool sameDetail = Commitment(detail).AsSpan().SequenceEqual(saved);
        bool sameFact = Commitment(fact).AsSpan().SequenceEqual(published);
        if (sameDetail && sameFact && !HasTracePlaceholder(fact.Text, detail)) return true;

        var local = TraceSeal(fact.Text, detail);
        if (local.AsSpan().SequenceEqual(saved))
        {
            if (sameFact) return true;
            fact = fact with { Text = "[redacted]" };
            return Commitment(fact).AsSpan().SequenceEqual(published);
        }

        var original = fact;
        if (!sameDetail || !sameFact)
        {
            bool call = row.Role == StoredMessageRole.Model && hasResult && !row.Payload.Element.TryGetProperty("syncHistory", out _);
            if ((call || row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                row.Id.StartsWith("result_", StringComparison.Ordinal) || ProtocolResult(row)) && LegacyFiltered(fact.Text))
                original = fact with { Text = "[redacted]" };
            if (!Commitment(original).AsSpan().SequenceEqual(published) ||
                !Commitment(LegacyDetail(detail)).AsSpan().SequenceEqual(saved)) return false;
        }
        Execute(tx, "UPDATE sync_details SET commitment=$seal WHERE portable=$id", ("$seal", local), ("$id", fact.Id));
        fact = original;
        return true;
    }

    public sealed record AnswerBinding(string Root, string Wire, string Local, string Conversation, bool Imported, bool UserVideo = false);

    // Resolve the exact active message, never a peer-supplied path or an entire history snapshot.
    public AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null, bool userVideo = false)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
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
}
