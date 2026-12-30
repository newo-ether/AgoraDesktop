using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;
using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncDetails;
using static Agora.Storage.SyncFamilyRows;
using static Agora.Storage.SyncHistoryEdits;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMediaFiles;
using static Agora.Storage.SyncMediaRows;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncProjectionCache;
using static Agora.Storage.SyncRootRows;
using static Agora.Storage.SyncWireFacts;

namespace Agora.Storage;

// One projection cache per store. Preflight hashes files outside the gate. Capture verifies inside the caller’s transaction.
internal sealed class SyncCapture(ConversationWriter session, string mediaDirectory)
{
    private readonly SyncProjectionCache projections = new();

    private SyncChat CaptureMember(SqliteTransaction tx, string root, string id, SyncMediaIndex media, bool child,
        Dictionary<string, string>? priorMedia = null, Dictionary<string, long>? sizes = null)
    {
        var chat = ReadConversation(tx, id) ?? throw new SyncUnavailableException("Conversation no longer exists.");
        var metadata = chat.Payload.Element;
        if ((child ? AgentParent(chat) == null : (metadata.TryGetProperty("origin", out var origin) && origin.ToString() != "user") ||
            (metadata.TryGetProperty("parentConversationId", out var parent) && parent.ValueKind != JsonValueKind.Null)) ||
            (metadata.TryGetProperty("taskId", out var task) && task.ValueKind != JsonValueKind.Null))
            throw new SyncUnavailableException("Choose a user chat without linked agent or task ownership.");
        bool full = ScalarLong(tx, "SELECT count(*) FROM sync_full WHERE root=$r", ("$r", root)) != 0;
        if (ScalarLong(tx, "SELECT count(*) FROM runs WHERE conversation_id=$id", ("$id", id)) > (full ? 4096 : 256) ||
            ScalarLong(tx, "SELECT count(*) FROM messages WHERE conversation_id=$id", ("$id", id)) > (full ? 8192 : 512))
            throw new SyncUnavailableException("This conversation exceeds the sync profile limits.", "limit");

        var runs = ReadRuns(tx, id);
        if (runs.Any(run => run.IsLive))
            throw new SyncUnavailableException("Wait for generation to finish before sharing.", "busy");
        if (runs.Any(run => run.Payload.Element.TryGetProperty("legacyAmbiguous", out var marker) &&
                marker.ValueKind != JsonValueKind.False))
            throw new SyncUnavailableException("Cannot share imported history with ambiguous generations.");
        bool reuse = full && media.AllowPending && priorMedia == null;
        var cached = reuse ? projections.Reuse(tx, root, id) : new ReusableRows();
        var missing = cached.Missing(runs);
        List<StoredMessage> rows = missing == "[]" ? [] : ReadMessages(tx, id, missing);
        var total = rows.Count + cached.Rows.Count;
        if (total == 0 && child) return new(root, chat.Title, [], [], full);
        if (total == 0) throw new SyncUnavailableException("Send a text message before sharing.");
        var map = ReadBindings(tx, root, cached.Rows.Count == 0 ? null : rows);
        var portable = new Dictionary<(int Kind, string Local), string>();
        var owners = rows.Select(row => row.RunId).Concat(cached.Runs).ToHashSet();
        foreach (var row in cached.Rows) portable.Add((1, row.Local), row.Row.Id);
        var parents = runs.ToDictionary(r => r.Id, r => r.ParentRunId);
        string? RunParent(string? key)
        {
            // A local empty Run can remain as a structural ancestor after a branch deletion.
            int hops = 0;
            while (key != null && !owners.Contains(key))
            {
                if (++hops > runs.Count || !parents.TryGetValue(key, out key))
                    throw new SyncUnavailableException("Invalid generation ancestry.");
            }
            return key;
        }
        foreach (var run in runs)
            if (owners.Contains(run.Id)) portable.Add((0, run.Id), map.GetValueOrDefault((0, run.Id))?.Portable ?? FreshSyncId());
        foreach (var row in rows)
            portable.Add((1, row.Id), map.GetValueOrDefault((1, row.Id))?.Portable ?? FreshSyncId());
        if (!full && map.Keys.Any(key => !portable.ContainsKey(key)))
            throw new SyncUnavailableException("The legacy text history changed.");

        var edited = new HashSet<string>();
        var additions = new List<(int Kind, string Local, byte[] Seal)>();
        var newDetails = new List<(string Key, string Detail, string Text)>();
        void Bind<T>(int kind, string local, T value, string owner)
        {
            var seal = Commitment(value);
            if (map.TryGetValue((kind, local), out var stored))
            {
                if (!seal.AsSpan().SequenceEqual(stored.Commitment)) edited.Add(owner);
            }
            else
            {
                // A settled Run cannot gain facts under its existing identity.
                if (kind == 1 && map.ContainsKey((0, owner))) edited.Add(owner);
                additions.Add((kind, local, seal));
            }
        }

        var outgoingRuns = runs.Where(r => owners.Contains(r.Id)).Select(run =>
        {
            var entry = new SyncRun(portable[(0, run.Id)],
                RunParent(run.ParentRunId) is { } parent ? portable[(0, parent)] : null,
                (int)run.Status, run.StartedAt, run.EndedAt!.Value);
            Bind(0, run.Id, entry, run.Id);
            return entry;
        }).OrderBy(run => run.Id, StringComparer.Ordinal).ToArray();
        if (media.AllowPending) sizes ??= ReadSizes(tx, root);
        var files = new OutgoingFiles(media, sizes);
        foreach (var saved in cached.Rows)
            foreach (var slot in saved.Files) files.Map(slot.Path, slot.Reference);
        Dictionary<string, (string Wire, byte[] Seal)> details = rows.Count == 0 ? [] : ReadDetails(tx, root, id, missing);
        var external = new HashSet<string>();
        var runByMessage = rows.ToDictionary(r => r.Id, r => r.RunId);
        var additionsToCache = new List<ProjectedRow>();
        var callParents = rows.Where(ProtocolResult).Select(row => (row.ParentId, row.RunId)).ToHashSet();
        var outgoingMessages = rows.Select(row =>
        {
            if (reuse) files.Recording = [];
            var entry = MessageFact(row, portable[(1, row.Id)],
                row.ParentId is null ? null : portable[(1, row.ParentId)], portable[(0, row.RunId)], full);
            bool hasStored = details.TryGetValue(entry.Id, out var stored);
            string? Reference(string key)
            {
                if (runByMessage.GetValueOrDefault(key) != row.RunId) external.Add(row.RunId);
                return portable.GetValueOrDefault((1, key));
            }
            var detail = full ? ProjectBoundDetail(row, Reference, files,
                media.AllowPending ? stored.Wire ?? priorMedia?.GetValueOrDefault(row.Id) : null,
                media.AllowPending || PriorDetail(stored.Wire) != stored.Wire) : null;
            if (hasStored)
            {
                if (!full || !UsePublishedTrace(tx, row, callParents.Contains((row.Id, row.RunId)), ref entry,
                        ref detail, map[(1, row.Id)].Commitment, stored, media.AllowPending))
                {
                    if (!MediaReferences(stored.Wire).SetEquals(MediaReferences(detail)))
                        throw new SyncUnavailableException("A previously shared attachment changed.", "media");
                    edited.Add(row.RunId);
                    detail = stored.Wire;
                }
            }
            else
            {
                if (detail is not null) newDetails.Add((entry.Id, detail, entry.Text));
                Bind(1, row.Id, entry, row.RunId);
            }
            var projected = entry with { Detail = detail };
            if (reuse) additionsToCache.Add(new(row.Id, projected, StringField(row.Payload.Element, "planSnapshotJson"),
                files.Recording!.ToArray()));
            return projected;
        }).Concat(cached.Rows.Select(p => p.Row)).OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
        if (edited.Count != 0)
        {
            if (!full || priorMedia != null) throw new SyncUnavailableException("Shared history changed during capture.");
            // A revision allocates new node IDs, not new file permissions. Keep
            // binding the old slots to their original hashes on the second pass.
            var inherited = new Dictionary<string, string>();
            foreach (var saved in cached.Rows)
                if (saved.Row.Detail != null) inherited.Add(saved.Local, saved.Row.Detail);
            if (media.AllowPending)
                foreach (var row in rows)
                    if (details.TryGetValue(portable[(1, row.Id)], out var bound))
                        inherited.Add(row.Id, bound.Wire);
            ReissueGenerations(tx, root, edited, outgoingRuns, outgoingMessages, portable);
            return CaptureMember(tx, root, id, media, child, inherited, sizes);
        }
        foreach (var (kind, local, seal) in additions)
            AddBinding(tx, root, id, kind, local, portable[(kind, local)], seal);
        foreach (var (key, detail, text) in newDetails) RememberDetail(tx, key, detail, detail, text);
        var result = new SyncChat(root, chat.Title, outgoingRuns, outgoingMessages, full, files.Manifest);
        if (full)
        {
            var snapshots = rows.Where(r => StringField(r.Payload.Element, "planSnapshotJson") != null)
                .ToDictionary(r => portable[(1, r.Id)], r => StringField(r.Payload.Element, "planSnapshotJson")!);
            foreach (var saved in cached.Rows)
                if (saved.Plan != null) snapshots.Add(saved.Row.Id, saved.Plan);
            result = result with { Snapshots = snapshots };
        }
        try
        {
            ValidateSyncChat(result);
            SaveSizes(tx, result);
            if (reuse) projections.RememberProjections(tx, root, id, additionsToCache, portable, external);
        }
        catch (InvalidDataException e) { throw new SyncUnavailableException(e.Message); }
        return result;
    }

    // Hash and copy outside the store gate. The write transaction rereads the
    // grant, graph and file stamps and rejects a racing change before publishing.
    internal SyncMediaIndex PrepareSyncMedia(string pair, string? root, string? id, bool upgrading = false,
        bool allowPendingMedia = false)
    {
        IReadOnlyList<StoredMessage> rows;
        SyncMediaIndex media;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        lock (session.Gate)
        {
            media = new SyncMediaIndex(mediaDirectory, allowPendingMedia);
            using var tx = session.Connection.BeginTransaction(deferred: true);
            if (root != null && !CanSyncRoot(tx, pair, root)) return media;
            if (!upgrading)
            {
                using var query = Command(tx, """
                    SELECT conversation_id FROM sync_roots JOIN sync_full USING(root)
                    WHERE pair=$p AND (root=$r OR conversation_id=$id)
                    """, ("$p", pair), ("$r", root), ("$id", id));
                if (query.ExecuteScalar() is not string active) return media;
                id = active;
            }
            if (ScalarLong(tx, "SELECT count(*) FROM messages WHERE conversation_id=$id", ("$id", id)) > 8192)
                throw new SyncUnavailableException("This conversation exceeds the sync profile limits.", "limit");
            var runs = ReadRuns(tx, id!);
            if (runs.Any(run => run.IsLive))
                throw new SyncUnavailableException("Wait for generation to finish before sharing.", "busy");
            var family = SyncFamilyIds(tx, id!);
            var all = new List<StoredMessage>();
            long total = 0;
            foreach (var member in family)
            {
                total += ScalarLong(tx, "SELECT count(*) FROM messages WHERE conversation_id=$id", ("$id", member));
                if (total > 8192)
                    throw new SyncUnavailableException("This family exceeds the history limit.", "limit");
                var cached = allowPendingMedia && !upgrading && root != null
                    ? projections.Reuse(tx, root, member) : new ReusableRows();
                foreach (var row in cached.Rows)
                    foreach (var file in row.Files) paths.Add(file.Path);
                var missing = cached.Missing(member == id ? runs : ReadRuns(tx, member));
                if (missing == "[]") continue;
                // Only these top-level fields can reference files (including tool images).
                // Keep the full validation in CaptureMember, inside the write transaction.
                using var candidates = Command(tx, """
                    SELECT id,conversation_id,parent_id,run_id,run_sequence,role,status,timestamp,
                           model_name,consumed_at_pass,json_remove(payload,'$.text','$.thoughts','$.thoughtTitle')
                    FROM messages AS m WHERE conversation_id=$id
                        AND run_id IN (SELECT value FROM json_each($missing)) AND EXISTS (
                        SELECT 1 FROM json_each(m.payload) AS j
                        WHERE j.key IN ('images','attachmentMeta','segments','toolCallJson')
                        AND j.type != 'null' AND (j.type != 'array' OR j.value != '[]')
                        AND CASE WHEN j.key='segments' AND j.type='array' THEN EXISTS (
                            SELECT 1 FROM json_each(j.value) segment WHERE segment.type='object'
                            AND CASE WHEN segment.type='object'
                                THEN json_array_length(segment.value,'$.toolImages')>0 ELSE 0 END)
                            ELSE 1 END
                        AND NOT (j.key='attachmentMeta' AND j.value='{"items":[]}'))
                    ORDER BY run_id,run_sequence
                    """, ("$id", member), ("$missing", missing));
                using var reader = candidates.ExecuteReader();
                while (reader.Read()) all.Add(ReadMessageRow(reader));
            }
            rows = all;
            tx.Commit();
        }
        foreach (var path in paths) media.Index(path);
        foreach (var row in rows) ExportDetail(row, key => key, media.Index);
        return media;
    }

    internal SyncChat CaptureSync(SqliteTransaction tx, string root, string id, SyncMediaIndex media)
    {
        var first = CaptureMember(tx, root, id, media, false);
        if (!first.Full) return first;
        var saved = ReadMembers(tx, root);
        var ids = new Dictionary<string, string> { [id] = root };
        var parts = new List<SyncChat>();
        var members = new List<SyncMember>();
        foreach (var local in SyncFamilyIds(tx, id))
        {
            var chat = ReadConversation(tx, local)!;
            var part = local == id ? first : CaptureMember(tx, root, local, media, true);
            parts.Add(part);
            var (key, prior) = saved.GetValueOrDefault(local);
            key ??= local == id ? root : FreshSyncId();
            ids[local] = key;
            var payload = chat.Payload.Element;
            var plan = (prior ?? SyncPlan.Empty).Observe(StringField(payload, "todoJson"), StringField(payload, "goalJson"));
            SaveMember(tx, root, key, local, plan);
            members.Add(new(key, local == id ? null : ids[AgentParent(chat)!], chat.Title,
                part.Runs.Select(r => r.Id).ToArray(), plan.Encode()));
        }
        if (saved.Keys.Any(k => !ids.ContainsKey(k))) throw new InvalidDataException("Missing family member.");
        var snapshots = parts.SelectMany(c => c.Snapshots ?? new Dictionary<string, string>()).ToDictionary();
        var result = first with
        {
            Runs = parts.SelectMany(c => c.Runs).OrderBy(r => r.Id, StringComparer.Ordinal).ToArray(),
            Messages = parts.SelectMany(c => c.Messages).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            Blobs = parts.SelectMany(c => c.Blobs ?? []).OrderByDescending(b => b.Size).DistinctBy(b => b.Hash)
                .OrderBy(b => b.Hash, StringComparer.Ordinal).ToArray(),
            Members = members.Count == 1 && members[0].Plan == SyncPlan.Empty.Encode() ? null :
                members.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            Snapshots = snapshots.Count == 0 ? null : snapshots
        };
        // CaptureMember already checked the entire graph for a single owner.
        // Only new membership metadata or merged subtrees need another pass.
        if (parts.Count != 1 || result.Members != null) ValidateSyncChat(result);
        FamilyOwners(result);
        return result;
    }
}
