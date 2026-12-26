using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agora.Storage;

public sealed class SyncRetentionException() : InvalidOperationException("Save recovered work and resolve shared trash first.");

public sealed partial class SqliteConversationStore
{
    // A sync root names one explicit grant to one pair. Nulling its owner permanently
    // retires the incarnation, including when an archive replaces the local graph.
    public IReadOnlyDictionary<string, string> SharedSync(string pair) => ListSharedSync(pair, false);
    public IReadOnlyDictionary<string, string> FullSync(string pair) => ListSharedSync(pair, true);

    private IReadOnlyDictionary<string, string> ListSharedSync(string pair, bool fullOnly)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            var grants = ReadGrants(tx, pair, fullOnly);
            tx.Commit();
            return grants;
        }
    }

    private Dictionary<string, string> ReadGrants(SqliteTransaction tx, string pair, bool fullOnly = false)
    {
        using var cmd = Command(tx, """
            SELECT conversation_id,root FROM sync_roots LEFT JOIN sync_states USING(root)
            WHERE pair=$pair AND conversation_id IS NOT NULL
            AND ifnull(eviction,0)=0 AND ifnull(empty,0)=0 AND ifnull(json_extract(state,'$.deleted'),0)=0
            AND ($full=0 OR ifnull(paused,0)=0)
            AND ($full=0 OR root IN (SELECT root FROM sync_full)) ORDER BY root
            """, ("$pair", pair), ("$full", fullOnly));
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    // Revalidate the exact binding before serving an offer, a tree or a file chunk.
    public string? SyncConversationId(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            if (!CanSyncRoot(tx, pair, root)) return null;
            using var cmd = Command(tx, "SELECT conversation_id FROM sync_roots WHERE root=$root AND pair=$pair",
                ("$root", root), ("$pair", pair));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void IncludeSharedHistory(string pair)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            Execute(tx, """
                INSERT OR IGNORE INTO sync_full(root)
                SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL
                """, ("$pair", pair));
            tx.Commit();
        }
    }

    public string ShareSync(string pair, string conversationId, bool full = true)
    {
        CheckSyncId(pair);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var media = PrepareSyncMedia(pair, null, conversationId, full);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            if (ReadConversation(tx, conversationId) is null)
                throw new InvalidOperationException("Conversation no longer exists.");
            if (!ReadGrants(tx, pair).TryGetValue(conversationId, out string? root))
            {
                var prior = full ? Detached(tx, conversationId).SingleOrDefault() : default;
                root = prior.Root == null ? FreshSyncId() : NextGrant(tx, pair, prior.Root);
                GrantSync(tx, pair, root, conversationId);
                if (prior.Root != null) MoveBindings(tx, prior.Root, root);
            }
            if (full) Execute(tx, "INSERT OR IGNORE INTO sync_full(root) VALUES($r)", ("$r", root));
            CaptureSync(tx, root, conversationId, media);
            tx.Commit();
            return root;
        }
    }

    // The first accepted input and its grant share the caller's write transaction.
    // The active generation is exported only once its terminal state is committed.
    private void GrantNewSync(SqliteTransaction tx, string pair, string conversationId)
    {
        CheckSyncId(pair);
        var root = FreshSyncId();
        GrantSync(tx, pair, root, conversationId);
        Execute(tx, "INSERT INTO sync_full(root) VALUES($r)", ("$r", root));
    }

    public void UnshareSync(string pair, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        RetireSync(pair, conversationId);
    }

    public void ForgetSync(string pair, bool clearLocalTrash = false)
    {
        ExpireSyncTrash(pair);
        RetireSync(pair, null, clearLocalTrash);
    }

    // Only after explicit Forget on an unreadable single-pair profile. Keep the original
    // local graphs (including attachments), but never let the old roots accept history.
    public void ForgetLostSyncIdentity()
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            Execute(tx, """
                DELETE FROM conversations WHERE id IN (
                    SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                    WHERE eviction<>0 OR empty=1)
                AND NOT EXISTS(SELECT 1 FROM messages WHERE conversation_id=conversations.id)
                AND NOT EXISTS(SELECT 1 FROM runs WHERE conversation_id=conversations.id)
                """);
            Execute(tx, "DELETE FROM sync_recovery");
            Execute(tx, "DELETE FROM sync_states");
            Execute(tx, "DELETE FROM sync_nodes");
            Execute(tx, "DELETE FROM sync_members");
            Execute(tx, "UPDATE sync_roots SET conversation_id=NULL WHERE conversation_id IS NOT NULL");
            tx.Commit();
        }
    }

    private void RetireSync(string pair, string? conversationId, bool clearLocalTrash = false)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var cleanup = new List<Action>();
            if (conversationId == null)
            {
                if (clearLocalTrash)
                {
                    var trash = new List<string>();
                    using (var command = Command(tx, """
                        SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                        WHERE pair=$p AND conversation_id IS NOT NULL AND json_extract(state,'$.deleted')>0
                        """, ("$p", pair)))
                    using (var reader = command.ExecuteReader())
                        while (reader.Read()) trash.Add(reader.GetString(0));
                    foreach (var id in trash)
                    {
                        RequireIdleSync(tx, id, guardDraft: true);
                        cleanup.Add(StageConversationDeletion(tx, id));
                    }
                    // Release recovered conversations as ordinary local copies.
                    Execute(tx, "DELETE FROM sync_recovery WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p)",
                        ("$p", pair));
                }
                if (ScalarLong(tx, """
                    SELECT EXISTS(SELECT 1 FROM sync_recovery JOIN sync_roots USING(root) WHERE pair=$p)
                        OR EXISTS(SELECT 1 FROM sync_roots JOIN sync_states USING(root) WHERE pair=$p
                            AND conversation_id IS NOT NULL AND json_extract(state,'$.deleted')>0)
                    """, ("$p", pair)) != 0)
                    throw new SyncRetentionException();
                // Remove empty placeholders before retiring their grant. This
                // must not reveal an evicted or empty chat in the local Drawer.
                Execute(tx, """
                    DELETE FROM conversations WHERE id IN (
                        SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                        WHERE pair=$p AND (eviction<>0 OR empty=1))
                    AND NOT EXISTS(SELECT 1 FROM messages WHERE conversation_id=conversations.id)
                    AND NOT EXISTS(SELECT 1 FROM runs WHERE conversation_id=conversations.id)
                    """, ("$p", pair));
                Execute(tx, """
                    DELETE FROM sync_states WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p)
                    """, ("$p", pair));
            }
            else
            {
                if (ScalarLong(tx, "SELECT count(*) FROM sync_hidden WHERE conversation_id=$id", ("$id", conversationId)) != 0)
                    throw new InvalidOperationException("This conversation is no longer available.");
                Execute(tx, "DELETE FROM sync_states WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p AND conversation_id=$id)",
                    ("$p", pair), ("$id", conversationId));
            }
            Execute(tx, """
                INSERT OR IGNORE INTO sync_members(root,member,conversation_id,plan)
                SELECT root,root,conversation_id,$empty FROM sync_roots JOIN sync_full USING(root)
                WHERE pair=$p AND conversation_id IS NOT NULL AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id)
                """, ("$empty", SyncPlan.Empty.Encode()), ("$p", pair), ("$id", conversationId));
            Execute(tx, """
                DELETE FROM sync_nodes WHERE root NOT IN (SELECT root FROM sync_members WHERE root=member) AND root IN (
                    SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id))
                """, ("$pair", pair), ("$id", conversationId));
            Execute(tx, """
                UPDATE sync_roots SET conversation_id=NULL WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id)
                """, ("$pair", pair), ("$id", conversationId));
            Execute(tx, """
                DELETE FROM sync_members WHERE root IN (SELECT root FROM sync_roots WHERE conversation_id IS NULL)
                AND root NOT IN (SELECT root FROM sync_members WHERE root=member)
                """);
            tx.Commit();
            foreach (var finish in cleanup) finish();
        }
    }

    private void GrantSync(SqliteTransaction tx, string pair, string root, string conversationId, bool publisher = true)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE conversation_id=$id",
                ("$id", conversationId)) != 0)
            throw new SyncUnavailableException("This conversation is already shared with another device pair.");
        Execute(tx, "INSERT INTO sync_roots(root,pair,conversation_id) VALUES($root,$pair,$id)",
            ("$root", root), ("$pair", pair), ("$id", conversationId));
        SaveState(tx, InitialState(root, ReadConversation(tx, conversationId)!, publisher));
    }

    // The full graph is the durable source of pending additions. The portable
    // identities are committed before the caller can sign or send a snapshot.
    public IReadOnlyList<SyncChat> ExportSync(string pair)
    {
        var snapshots = new List<SyncChat>();
        foreach (var root in SharedSync(pair).Values)
            if (ExportSyncRoot(pair, root) is { } chat) snapshots.Add(chat);
        return snapshots;
    }

    public SyncChat? ExportSyncRoot(string pair, string root) => ExportSyncRoot(pair, root, null);

    public SyncChat? ExportSyncRoot(string pair, string root, Action<string>? failure, bool allowPendingMedia = false)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        try
        {
            var media = PrepareSyncMedia(pair, root, null, allowPendingMedia: allowPendingMedia);
            lock (gate)
            {
                using var tx = connection.BeginTransaction();
                if (!CanSyncRoot(tx, pair, root)) return null;
                using var cmd = Command(tx, "SELECT conversation_id FROM sync_roots WHERE root=$root AND pair=$pair",
                    ("$root", root), ("$pair", pair));
                if (cmd.ExecuteScalar() is not string id) return null;
                var chat = CaptureSync(tx, root, id, media);
                tx.Commit();
                return chat;
            }
        }
        catch (Exception error) when (error is SyncUnavailableException or JsonException or
            InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Never expose filenames or input payloads through a UI diagnostic.
            failure?.Invoke(error switch
            {
                SyncUnavailableException unavailable => unavailable.Code,
                IOException or UnauthorizedAccessException => "media",
                InvalidDataException { Message: "Missing, invalid or unavailable sync attachment." } => "media",
                _ => "unsupported"
            });
            return null;
        }
    }

    public sealed class SyncUnavailableException(string message, string code = "unsupported") : InvalidOperationException(message)
    {
        public string Code { get; } = code;
    }

    private sealed record SyncBinding(string Portable, byte[] Commitment);

    private static string FreshSyncId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    // Retain the original v4 commitment byte sequence when enriching a text grant.
    private static byte[] Commitment<T>(T value)
    {
        // Preserve the existing JSON representation, including escaping and property order.
        // Stream large seals through the serializer's pooled writer instead of copying the
        // entire serialized object into a second, short-lived array.
        static byte[] Digest<TValue>(TValue item, bool large)
        {
            if (!large) return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item));
            using var hash = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            JsonSerializer.Serialize(sink, item);
            sink.FlushFinalBlock();
            return hash.Hash!;
        }

        return value is SyncMessage m
            ? Digest(new { m.Id, m.ParentId, m.RunId, m.Sequence, m.Role, m.Status, m.Timestamp, m.Text, m.Model },
                m.Text.Length >= 16384)
            : Digest(value, value is string { Length: >= 16384 });
    }

    // The seal covers the whole detail, but only the attachment references are
    // immutable between two projections of one message. A real text-only
    // edit can be reissued as a new generation without reauthorizing files.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, HashSet<string>> MediaByDetail = new();

    private static HashSet<string> MediaReferences(string? wire) =>
        wire == null ? [] : MediaByDetail.GetValue(wire, ParseMediaReferences);

    private static HashSet<string> ParseMediaReferences(string wire)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        if (wire is null) return references;
        try
        {
            using var document = JsonDocument.Parse(wire);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SyncUnavailableException("A previously shared attachment changed.", "media");
            static void AddArtifacts(JsonElement parent, string property, HashSet<string> target)
            {
                if (!parent.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) return;
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("path", out var path) &&
                        path.ValueKind == JsonValueKind.String)
                        target.Add(path.GetString()!);
            }
            if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                foreach (var image in images.EnumerateArray())
                    if (image.ValueKind == JsonValueKind.String) references.Add(image.GetString()!);
            if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
                foreach (var segment in segments.EnumerateArray())
                    if (segment.ValueKind == JsonValueKind.Object) AddArtifacts(segment, "toolImages", references);
            if (root.TryGetProperty("attachmentMeta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("originalUri", out var uri) && uri.ValueKind == JsonValueKind.String)
                        references.Add(uri.GetString()!);
                    AddArtifacts(item, "imageArtifacts", references);
                }
            return references;
        }
        catch (JsonException)
        {
            throw new SyncUnavailableException("A previously shared attachment changed.", "media");
        }
    }

    private void AddBinding(SqliteTransaction tx, string root, string conversationId,
        int kind, string local, string portable, byte[] commitment) =>
        Execute(tx, """
            INSERT INTO sync_nodes(root,conversation_id,kind,local_id,portable,commitment)
            VALUES($root,$conversation,$kind,$id,$portable,$commitment)
            """, ("$root", root), ("$conversation", conversationId), ("$kind", kind),
            ("$id", local), ("$portable", portable), ("$commitment", commitment));

    private Dictionary<(int Kind, string Local), SyncBinding> ReadBindings(SqliteTransaction tx, string root,
        List<StoredMessage>? changed = null)
    {
        const string select = "SELECT kind,local_id,portable,commitment FROM sync_nodes WHERE root=$root";
        using var cmd = changed == null ? Command(tx, select, ("$root", root)) :
            Command(tx, select + " AND kind=0 UNION ALL " + select +
                " AND kind=1 AND local_id IN (SELECT value FROM json_each($ids))",
                ("$root", root), ("$ids", JsonSerializer.Serialize(changed.Select(m => m.Id))));
        using var reader = cmd.ExecuteReader();
        var map = new Dictionary<(int, string), SyncBinding>();
        while (reader.Read()) map.Add((reader.GetInt32(0), reader.GetString(1)),
            new SyncBinding(reader.GetString(2), (byte[])reader[3]));
        return map;
    }

    private static SyncMessage MessageFact(StoredMessage row, string key, string? parent, string owner, bool full) =>
        new(key, parent, owner, row.RunSequence, (int)row.Role, (int)row.Status, row.Timestamp,
            full ? HistoryText(row) : PlainText(row), row.ModelName);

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
        var cached = reuse ? Reuse(tx, root, id) : new ReusableRows();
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
            if (reuse) additionsToCache.Add(new(row.Id, projected, PlanField(row.Payload.Element, "planSnapshotJson"),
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
            var snapshots = rows.Where(r => PlanField(r.Payload.Element, "planSnapshotJson") != null)
                .ToDictionary(r => portable[(1, r.Id)], r => PlanField(r.Payload.Element, "planSnapshotJson")!);
            foreach (var saved in cached.Rows)
                if (saved.Plan != null) snapshots.Add(saved.Row.Id, saved.Plan);
            result = result with { Snapshots = snapshots };
        }
        try
        {
            ValidateSyncChat(result);
            SaveSizes(tx, result);
            if (reuse) RememberProjections(tx, root, id, additionsToCache, portable, external);
        }
        catch (InvalidDataException e) { throw new SyncUnavailableException(e.Message); }
        return result;
    }

    private static string PlainText(StoredMessage row)
    {
        var payload = row.Payload.Element;
        static bool Present(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => false,
            JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
            JsonValueKind.Array => value.GetArrayLength() > 0,
            _ => true
        };
        static bool HasAttachments(JsonElement value)
        {
            if (!Present(value)) return false;
            // The desktop composer emits encoded {"items":[]} even for a text-only send.
            if (value.ValueKind != JsonValueKind.String) return true;
            try
            {
                using var document = JsonDocument.Parse(value.GetString()!);
                return document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 0;
            }
            catch (JsonException) { return true; }
        }
        static bool Restricted(JsonElement block) =>
            block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var type) ||
            type.ToString() is not ("answer" or "thinking" or "thought" or "error" or "text") ||
            block.EnumerateObject().Any(field => field.Name.StartsWith("tool", StringComparison.Ordinal)
                && Present(field.Value));

        if (row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
            row.Id.StartsWith("result_", StringComparison.Ordinal) ||
            payload.EnumerateObject().Any(field => field.Name == "attachmentMeta"
                ? HasAttachments(field.Value)
                : field.Name is "toolCallJson" or "toolCall" or "images" or "draftAttachments" or "subagentReceipts"
                    or "source" && Present(field.Value)) ||
            payload.TryGetProperty("segments", out var segments) && Present(segments) &&
                (segments.ValueKind != JsonValueKind.Array || segments.EnumerateArray().Any(Restricted)) ||
            !payload.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            throw new SyncUnavailableException("Choose a plain text chat without attachments, tools or automation.");
        return text.GetString()!;
    }
}
