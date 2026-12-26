using Agora.Runtime;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Wire strings in cached local Runs are immutable. Reuse the validation of
    // their exact bytes, but recheck every external link against this incoming graph.
    private sealed record CheckedDetail(string? Kind, string[] Calls);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, CheckedDetail> CheckedDetails = new();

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
            var oldRuns = existing?.Runs.ToDictionary(r => r.Id) ?? [];
            var oldRows = existing?.Messages.ToDictionary(m => m.Id) ?? [];
            var upgrades = new Dictionary<string, SyncMessage>();
            var reused = new Dictionary<string, CheckedDetail>();
            var details = new Dictionary<string, JsonObject>();
            foreach (var row in chat.Messages)
            {
                if (row.Detail == null) continue;
                if (allowPendingMedia && oldRows.GetValueOrDefault(row.Id) == row &&
                    CheckedDetails.TryGetValue(row.Detail, out var validated))
                    reused.Add(row.Id, validated);
                else details.Add(row.Id, ReadDetail(row.Detail));
            }
            string? Kind(string key)
            {
                if (reused.TryGetValue(key, out var hit)) return hit.Kind;
                if (details.GetValueOrDefault(key)?["kind"] is not { } node) return null;
                return node is JsonValue value && value.TryGetValue<string>(out var kind)
                    ? kind : throw new InvalidDataException("Invalid message kind.");
            }
            var calls = chat.Messages.Where(m => m.ParentId != null && Kind(m.Id) == "result")
                .Select(m => (m.ParentId, m.RunId)).ToHashSet();
            foreach (var run in chat.Runs)
                if (oldRuns.TryGetValue(run.Id, out var previous) && run != previous)
                    throw new InvalidDataException("A shared generation changed.");
            foreach (var row in chat.Messages)
            {
                if (hidden.Contains(row.Id) && !oldRows.ContainsKey(row.Id)) continue;
                if (oldRows.TryGetValue(row.Id, out var previous))
                {
                    if (row == previous || (row.Detail == null || previous.Detail == null) &&
                        (row with { Detail = null }) == (previous with { Detail = null })) continue;
                    bool call = calls.Contains((row.Id, row.RunId));
                    if (allowPendingMedia && CanEnrichTrace(previous, row, call))
                    {
                        upgrades.Add(row.Id, row);
                        continue;
                    }
                    if (allowPendingMedia && CanEnrichTrace(row, previous, call)) continue;
                }
                else if (!oldRuns.ContainsKey(row.RunId)) continue;
                throw new InvalidDataException("A shared message conflicts with immutable history.");
            }
            var newRuns = chat.Runs.Where(r => !hidden.Contains(r.Id) && !oldRuns.ContainsKey(r.Id)).ToArray();
            var newRows = chat.Messages.Where(m => !hidden.Contains(m.Id) && !oldRows.ContainsKey(m.Id)).ToArray();
            var enriched = chat.Messages.Where(row => !hidden.Contains(row.Id) && row.Detail != null
                && oldRows.TryGetValue(row.Id, out var old) && old.Detail == null).ToDictionary(m => m.Id);
            foreach (var (key, row) in upgrades) enriched[key] = row;
            if (existing is not null)
                ValidateSyncChat(new(chat.Root, existing.Title, existing.Runs.Concat(newRuns).ToArray(),
                    existing.Messages.Select(m => enriched.GetValueOrDefault(m.Id) ?? m).Concat(newRows).ToArray(), existing.Full));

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
            foreach (var row in newRows)
                if (details.TryGetValue(row.Id, out var detail))
                    local[row.Id] = SyncRowPrefix(row, detail) + local[row.Id];
            var messages = chat.Messages.ToDictionary(row => row.Id);
            foreach (var (key, validated) in reused)
                foreach (var call in validated.Calls)
                    if (!messages.TryGetValue(call, out var targetRow) || targetRow.RunId != messages[key].RunId ||
                        !hidden.Contains(key) && hidden.Contains(call))
                        throw new InvalidDataException("Invalid message detail.");
            var mapped = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var (key, detail) in details)
            {
                var row = messages[key];
                bool ignored = hidden.Contains(key);
                string? Round(string remote) => messages.TryGetValue(remote, out var target) && target.RunId == row.RunId
                    ? ignored ? remote : hidden.Contains(remote) ? null : local[remote] : null;
                try
                {
                    if (enriched.ContainsKey(key) && !local[key].StartsWith(SyncRowPrefix(row, detail), StringComparison.Ordinal))
                        throw new InvalidDataException("Shared message kind changed.");
                    bool importing = !ignored && (!oldRows.ContainsKey(key) || enriched.ContainsKey(key));
                    var links = new List<string>();
                    bool hasFiles = false;
                    var body = new DetailMapper(true, remote =>
                    {
                        links.Add(remote);
                        return Round(remote);
                    }, path =>
                    {
                        hasFiles = true;
                        return files.Resolve(path, importing);
                    }, allowPendingMedia).Project(detail);
                    if (allowPendingMedia && !hasFiles)
                        CheckedDetails.AddOrUpdate(row.Detail!, new(Kind(key), links.ToArray()));
                    if (!ignored) mapped.Add(key, body);
                }
                catch (Exception error) when (error is InvalidOperationException or JsonException or FormatException)
                {
                    throw new InvalidDataException("Invalid message detail.", error);
                }
            }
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

            // Never take the cursor from a local sibling. Even an implicit selection
            // on an older graph gets priority over the first deterministic remote edge.
            void FillGaps(string table, IEnumerable<BranchSelection> old, IEnumerable<BranchSelection> incoming)
            {
                var target = existing?.Runs.ToDictionary(r => r.Id, _ => id) ?? [];
                if (existing != null)
                {
                    var priorIds = ReadMembers(tx, chat.Root).ToDictionary(x => x.Value.Member, x => x.Key);
                    foreach (var member in existing.Members ?? [])
                        foreach (var run in member.Runs) target[run] = priorIds[member.Id];
                }
                foreach (var (run, owner) in owners) target[run] = owner;
                var destinations = table == "run_selections"
                    ? target.Where(k => local.ContainsKey(k.Key)).ToDictionary(k => local[k.Key], k => k.Value)
                    : oldRows.Values.Concat(newRows).ToDictionary(m => local[m.Id], m => target[m.RunId]);
                foreach (var group in old.Concat(incoming).GroupBy(e => destinations[e.ChildId]))
                {
                    var selected = ReadSelections(tx, table, group.Key).Select(s => s.ParentId).ToHashSet();
                    foreach (var edge in group)
                        if (selected.Add(edge.ParentId)) WriteSelection(tx, table, group.Key, edge);
                }
            }
            FillGaps("run_selections",
                oldRuns.Values.OrderBy(r => r.StartedAt).ThenBy(r => local[r.Id], StringComparer.Ordinal)
                    .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])),
                newRuns.OrderBy(r => r.Id, StringComparer.Ordinal)
                    .Select(r => new BranchSelection(Parent(r.ParentId), local[r.Id])));
            // Parallel results can be siblings, and protocol side-chains attach below visible answers.
            // Only write default selections along paths that reach a visible message, preferring
            // the branch that continues to a visible descendant.
            var allRows = oldRows.Values.Concat(newRows).ToDictionary(row => row.Id, StringComparer.Ordinal);
            bool IsSyncProtocol(SyncMessage row) =>
                Kind(row.Id) is "tool" or "result" ||
                local[row.Id].StartsWith("tool_", StringComparison.Ordinal) ||
                local[row.Id].StartsWith("result_", StringComparison.Ordinal);
            var branchBearing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in allRows.Values)
            {
                if (IsSyncProtocol(row)) continue;
                string? cursor = row.Id;
                while (cursor is not null && branchBearing.Add(cursor))
                    cursor = allRows.TryGetValue(cursor, out var current) ? current.ParentId : null;
            }
            var continued = newRows.Select(row => row.ParentId).ToHashSet();
            FillGaps("message_selections",
                oldRows.Values.Where(m => branchBearing.Contains(m.Id))
                    .OrderBy(m => m.Timestamp).ThenBy(m => local[m.Id], StringComparer.Ordinal)
                    .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])),
                newRows.Where(m => branchBearing.Contains(m.Id))
                    .OrderBy(m => !continued.Contains(m.Id) && Kind(m.Id) == "result")
                    .ThenBy(m => m.Id, StringComparer.Ordinal)
                    .Select(m => new BranchSelection(Parent(m.ParentId), local[m.Id])));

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

    private static void CheckSyncId(string id)
    {
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Expected a canonical 32-byte sync identity.");
    }

    private sealed record BodySize(int Bytes);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyncMessage, BodySize> BodySizes = new();

    private static void ValidateSyncChat(SyncChat chat)
    {
        CheckSyncId(chat.Root);
        if (chat.Runs.Count < 1 || chat.Runs.Count > (chat.Full ? 4096 : 256) ||
            chat.Messages.Count < 1 || chat.Messages.Count > (chat.Full ? 8192 : 512) ||
            !chat.Full && chat.Blobs is { Count: > 0 })
            throw new InvalidDataException("Invalid sync profile or history size.");

        int remaining = chat.Full ? 160 * 1024 * 1024 : 384 * 1024;
        void Count(string text, int limit)
        {
            int size = text is null || text.Length > limit ? limit + 1 : Encoding.UTF8.GetByteCount(text);
            if (size > limit || (remaining -= size) < 0)
                throw new InvalidDataException("History exceeds the sync profile limit.");
        }

        Count(chat.Title, 4096);
        foreach (var member in chat.Members ?? [])
        {
            Count(member.Title, 4096);
            Count(member.Plan, 1_000_000);
        }
        if (chat.Snapshots is { Count: > 0 } snapshots)
        {
            var byId = chat.Messages.ToDictionary(m => m.Id);
            foreach (var (key, raw) in snapshots)
            {
                Count(raw, 1_000_000);
                if (!chat.Full || !byId.TryGetValue(key, out var row)) throw new InvalidDataException();
                var kind = row.Detail == null ? null : ReadDetail(row.Detail)["kind"]?.GetValue<string>();
                if (kind != "compact" && (row.Role != 0 || kind != null)) throw new InvalidDataException();
                try
                {
                    using var json = JsonDocument.Parse(raw);
                    var obj = json.RootElement;
                    if (obj.TryGetProperty("todos", out var list)) SyncPlan.ValidateValue(list.GetRawText(), false);
                    if (obj.TryGetProperty("goal", out var goal)) SyncPlan.ValidateValue(goal.GetRawText(), true);
                    foreach (var field in obj.EnumerateObject())
                        if (field.Name is not ("todos" or "goal" or "clearGoal") ||
                            field.Name == "clearGoal" && field.Value.GetBoolean() && obj.TryGetProperty("goal", out _))
                            throw new InvalidDataException();
                }
                catch (Exception e) when (e is InvalidOperationException or JsonException)
                { throw new InvalidDataException("Invalid frozen Plan.", e); }
            }
        }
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
            if (chat.Full && BodySizes.TryGetValue(row, out var knownSize))
            {
                if ((remaining -= knownSize.Bytes) < 0)
                    throw new InvalidDataException("History exceeds the sync profile limit.");
                continue;
            }
            int before = remaining;
            Count(row.Text, remaining);
            if (row.Detail is not null)
            {
                if (!chat.Full) throw new InvalidDataException("Details require an explicit full grant.");
                Count(row.Detail, remaining);
            }
            if (row.Model is not null) Count(row.Model, 4096);
            if (chat.Full) BodySizes.AddOrUpdate(row, new(before - remaining));
        }
        if (!runs.SetEquals(messages.Select(entry => entry.Item1)))
            throw new InvalidDataException("Each shared generation must include its messages.");

        // Full snapshots must be self-contained. Never load pending, conflicting
        // or cyclic facts into the local graph or guess a missing parent.
        // IDs are already unique. Reachability needs only edges, not another
        // serialization and digest of every payload. Seals are checked at binding.
        static void CheckTree(Dictionary<string, string?> parents)
        {
            var depth = new Dictionary<string, int>(parents.Count, StringComparer.Ordinal);
            int walk = 0;
            foreach (var start in parents.Keys)
            {
                walk++;
                string? key = start;
                while (key != null)
                {
                    if (!depth.TryAdd(key, walk))
                    {
                        if (depth[key] == walk) throw new InvalidDataException("Cyclic shared history.");
                        break;
                    }
                    if (!parents.TryGetValue(key, out key)) throw new InvalidDataException("Incomplete shared history.");
                }
            }
        }
        CheckTree(chat.Runs.ToDictionary(r => r.Id, r => r.ParentId));
        CheckTree(chat.Messages.ToDictionary(m => m.Id, m => m.ParentId));
    }
}
