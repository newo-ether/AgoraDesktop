using static Agora.Storage.SyncWireFacts;
using System.Text.Json.Nodes;
using static Agora.Storage.SyncProjectionCache;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncHistoryPolicy;
using System.Security.Cryptography;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private const int SyncTotalLimit = 512 * 1024 * 1024;
    private const string MediaPrefix = "agora-media:";

    private static string MediaHash(string reference)
    {
        CheckMedia(reference.StartsWith(MediaPrefix, StringComparison.Ordinal));
        var hash = reference[MediaPrefix.Length..];
        CheckSyncId(hash);
        return hash;
    }

    private static void CheckMedia(bool valid)
    {
        if (!valid) throw new InvalidDataException("Missing, invalid or unavailable sync attachment.");
    }

    private static void CheckMediaPath(string path, string root)
    {
        // Do not resolve a UNC resource or any file outside the app's managed directory.
        CheckMedia(Path.IsPathFullyQualified(path) && path.Length > root.Length + 1 &&
            MediaComparer.Equals(path[..root.Length], root) && Path.EndsInDirectorySeparator(path[..(root.Length + 1)]) &&
            !path[(root.Length + 1)..].Contains(':') && MediaComparer.Equals(Path.GetFullPath(path), path));
        for (var dir = new FileInfo(path).Directory; dir != null; dir = dir.Parent)
            CheckMedia(!dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        CheckMedia(IsManagedFile(path, root));
    }

    private static SyncBlob InspectMedia(string path, string directory)
    {
        CheckMediaPath(path, directory);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckMedia(input.Length is >= 0 and <= SyncFileLimit);
        var hash = Convert.ToHexStringLower(SHA256.HashData(input));
        return new(hash, input.Length, path);
    }

    // Hash and copy outside the store gate. The write transaction rereads the
    // grant, graph and file stamps and rejects a racing change before publishing.
    private SyncMediaIndex PrepareSyncMedia(string pair, string? root, string? id, bool upgrading = false,
        bool allowPendingMedia = false)
    {
        IReadOnlyList<StoredMessage> rows;
        SyncMediaIndex media;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        lock (gate)
        {
            media = new SyncMediaIndex(MediaDirectory, allowPendingMedia);
            using var tx = connection.BeginTransaction(deferred: true);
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

    private sealed class SyncMediaIndex(string directory, bool allowPending)
    {
        private readonly Dictionary<string, (SyncBlob File, DateTime Modified)> entries = new(MediaComparer);
        private readonly Dictionary<string, SyncBlob> digests = new(StringComparer.Ordinal);
        private long bytes;
        private readonly HashSet<string> checkedPaths = new(MediaComparer);
        public string Directory { get; } = directory;
        public bool AllowPending { get; } = allowPending;

        public string Index(string path)
        {
            if (entries.TryGetValue(path, out var existing)) return MediaPrefix + existing.File.Hash;
            SyncBlob file;
            try { file = InspectMedia(path, Directory); }
            catch (Exception e) when (AllowPending && e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // A missing file is only recoverable if a prior immutable detail
                // supplies a digest. Resolve still rejects unpublished paths.
                return path;
            }
            Add(file);
            return MediaPrefix + file.Hash;
        }

        public void Add(SyncBlob blob)
        {
            entries.Add(blob.Path, (blob, File.GetLastWriteTimeUtc(blob.Path)));
            if (!digests.TryAdd(blob.Hash, blob)) return;
            bytes += blob.Size;
            if (!AllowPending) CheckMedia(digests.Count <= 1024 && bytes <= SyncTotalLimit);
        }

        public string? Existing(SyncBlob blob) =>
            digests.TryGetValue(blob.Hash, out var file) && (blob.Size == -1 || file.Size == blob.Size)
                ? file.Path : null;

        public void Pending(string path, SyncBlob blob) => entries.Add(path, (blob, default));

        public SyncBlob? Verified(string path, string hash)
        {
            if (!entries.TryGetValue(path, out var entry) || entry.File.Hash != hash || entry.File.Path == "") return null;
            try { return Resolve(path); }
            catch (Exception e) when (AllowPending && e is IOException or InvalidDataException or UnauthorizedAccessException)
            { return null; }
        }

        public SyncBlob Resolve(string path)
        {
            CheckMedia(entries.TryGetValue(path, out var entry));
            if (AllowPending && entry.File.Path == "") return entry.File;
            if (checkedPaths.Contains(path)) return entry.File;
            CheckMediaPath(path, Directory);
            var file = new FileInfo(path);
            CheckMedia(file.Length == entry.File.Size && file.LastWriteTimeUtc == entry.Modified);
            checkedPaths.Add(path);
            return entry.File;
        }
    }

    private sealed class OutgoingFiles(SyncMediaIndex media, Dictionary<string, long>? sizes = null)
    {
        private readonly Dictionary<string, SyncBlob> files = new(StringComparer.Ordinal);
        private long total;
        public IReadOnlyList<SyncBlob>? Manifest => files.Count == 0 ? null :
            files.Values.OrderBy(file => file.Hash, StringComparer.Ordinal).ToArray();

        public List<FileSlot>? Recording { get; set; }

        public string Map(string path) => Map(path, null);

        public string Map(string path, string? published)
        {
            SyncBlob file;
            if (media.AllowPending && published != null)
            {
                string hash = MediaHash(published);
                long size = sizes?.GetValueOrDefault(hash, -1L) ?? -1;
                file = media.Verified(path, hash) ?? new SyncBlob(hash, size, "");
            }
            else file = media.Resolve(path);
            if (!files.TryGetValue(file.Hash, out var previous) || previous.Path == "" && file.Path != "")
            {
                files[file.Hash] = file;
                total += Math.Max(0, file.Size) - Math.Max(0, previous?.Size ?? 0);
                CheckMedia(files.Count <= 1024 && total <= SyncTotalLimit);
            }
            var reference = MediaPrefix + file.Hash;
            Recording?.Add(new(path, reference));
            return reference;
        }
    }

    private static string FileSuffix(Stream input)
    {
        Span<byte> bytes = stackalloc byte[12];
        int read = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        input.Position = 0;
        var data = bytes[..read];
        if (data.StartsWith("%PDF-"u8)) return ".pdf";
        if (data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (data.StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
        if (data.StartsWith("GIF8"u8)) return ".gif";
        if (data.Length == 12 && data.StartsWith("RIFF"u8) && data[8..].SequenceEqual("WEBP"u8)) return ".webp";
        if (data.Length == 12 && data[4..8].SequenceEqual("ftyp"u8)) return ".mp4";
        return ".bin";
    }

    // The transport owns staged files. Only private, locally named copies enter a graph.
    // A bounded hint for response display. Verify containment and hash again before reuse.
    private readonly Dictionary<(string, string), string> recentMedia = [];
    public string? RecentMedia(string root, string digest)
    {
        lock (gate) return recentMedia.GetValueOrDefault((root, digest));
    }

    private sealed class IncomingFiles : IDisposable
    {
        private readonly SyncMediaIndex media;
        private readonly Dictionary<string, SyncBlob> offered = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> local = new(StringComparer.Ordinal);
        private readonly List<string> created = [];
        private readonly HashSet<string> used = new(StringComparer.Ordinal);
        private readonly HashSet<string> retained = new(MediaComparer);

        internal IncomingFiles(SyncMediaIndex media, SyncChat chat)
        {
            this.media = media;
            long total = 0;
            foreach (var file in chat.Blobs ?? [])
            {
                CheckSyncId(file.Hash);
                bool pending = media.AllowPending && file.Path == "";
                CheckMedia(chat.Full && (pending || !string.IsNullOrEmpty(file.Path)) &&
                    file.Size >= (pending ? -1 : 0) && file.Size <= SyncFileLimit && offered.TryAdd(file.Hash, file));
                total += Math.Max(0, file.Size);
                CheckMedia(total <= SyncTotalLimit && offered.Count <= 1024);
            }
        }

        public bool CanRepair { get; private set; }

        internal void Prepare()
        {
            foreach (var blob in offered.Values)
            {
                var path = media.Existing(blob);
                if (path == null && blob.Path == "")
                {
                    // An uncreated random private path, never a remote path or
                    // an empty file that an attachment reader could misidentify.
                    path = Path.Combine(media.Directory, "sync", Guid.NewGuid().ToString("N") + ".pending");
                    media.Pending(path, blob);
                }
                else CanRepair = true;
                local.Add(blob.Hash, path ?? Copy(blob));
            }
        }

        internal string Resolve(string reference, bool keep)
        {
            string hash = MediaHash(reference);
            if (!local.TryGetValue(hash, out var path)) throw new InvalidDataException("Undeclared attachment.");
            used.Add(hash);
            if (keep) retained.Add(path);
            return path;
        }

        public string? Repair(string oldPath, string? candidate)
        {
            if (candidate == null) return null;
            var file = media.Resolve(candidate);
            if (file.Path == "" || media.Verified(oldPath, file.Hash) != null) return null;
            retained.Add(candidate);
            return candidate;
        }

        private string Copy(SyncBlob file)
        {
            CheckMedia(Path.IsPathFullyQualified(file.Path) && !File.GetAttributes(file.Path).HasFlag(FileAttributes.ReparsePoint));
            using var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            CheckMedia(source.Length == file.Size);
            string folder = Path.Combine(media.Directory, "sync");
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
                if (dir.Exists) CheckMedia(!dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + FileSuffix(source));
            using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created.Add(path);
                source.CopyTo(target);
                target.Flush(true);
            }
            var verified = InspectMedia(path, media.Directory);
            CheckMedia(verified.Hash == file.Hash && verified.Size == file.Size);
            media.Add(verified);
            return path;
        }

        internal void Validate() => CheckMedia(used.Count == offered.Count);
        internal void Published(SqliteConversationStore store, string root)
        {
            created.RemoveAll(retained.Contains);
            foreach (var (hash, path) in local)
            {
                if (!retained.Contains(path)) continue;
                if (store.recentMedia.Count >= 256) store.recentMedia.Remove(store.recentMedia.Keys.First());
                store.recentMedia[(root, hash)] = path;
            }
        }
        public void Dispose()
        {
            foreach (var path in created)
                try { if (IsManagedFile(path, media.Directory)) File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ReportCleanupError(e); }
        }
    }

    private Dictionary<string, long> ReadSizes(SqliteTransaction tx, string root)
    {
        using var cmd = Command(tx, """
            SELECT hash,max(size) FROM sync_media JOIN sync_nodes USING(portable)
            WHERE root=$r GROUP BY hash
            """, ("$r", root));
        using var reader = cmd.ExecuteReader();
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read()) sizes.Add(reader.GetString(0), reader.GetInt64(1));
        return sizes;
    }

    // The typed reference stays in the immutable wire. Its length survives
    // eviction of the bytes and is forgotten with that exact message.
    private void SaveSizes(SqliteTransaction tx, SyncChat chat, HashSet<string>? hidden = null)
    {
        if (chat.Blobs is not { Count: > 0 }) return;
        var blobs = chat.Blobs.ToDictionary(b => b.Hash);
        foreach (var row in chat.Messages)
        {
            if (hidden?.Contains(row.Id) == true || row.Detail is null) continue;
            foreach (string reference in MediaReferences(row.Detail))
            {
                if (!blobs.TryGetValue(MediaHash(reference), out var file))
                    throw new InvalidDataException("Undeclared attachment.");
                Execute(tx, """
                    INSERT INTO sync_media(portable,hash,size) VALUES($id,$hash,$size)
                    ON CONFLICT(portable,hash) DO UPDATE SET size=excluded.size
                    WHERE excluded.size>=0 AND size<>excluded.size AND (size=-1 OR $verified)
                    """, ("$id", row.Id), ("$hash", file.Hash), ("$size", file.Size), ("$verified", file.Path != ""));
            }
        }
    }

    // Pair each local file with its original typed slot, independent of JSON
    // property order. Tool arguments and user text are never path authorities.
    private static bool MapMedia(JsonObject body, JsonObject other, Func<string, string?, string?> map)
    {
        bool changed = false;
        void Field(JsonNode? node, JsonNode? peer, string key)
        {
            if (node?[key] is JsonValue path && map(path.GetValue<string>(), peer?[key]?.GetValue<string>()) is { } next)
            {
                node[key] = next;
                changed = true;
            }
        }
        static JsonNode? At(JsonNode? list, int index) => list is JsonArray array && index < array.Count ? array[index] : null;
        void Artifacts(JsonNode? local, JsonNode? remote)
        {
            if (local is not JsonArray items) return;
            for (int i = 0; i < items.Count; i++) Field(items[i], At(remote, i), "path");
        }
        if (body["images"] is JsonArray images)
            for (int i = 0; i < images.Count; i++)
                if (images[i] is JsonValue path &&
                    map(path.GetValue<string>(), At(other["images"], i)?.GetValue<string>()) is { } next)
                {
                    images[i] = next;
                    changed = true;
                }
        if (body["segments"] is JsonArray segments)
            for (int i = 0; i < segments.Count; i++)
                Artifacts(segments[i]?["toolImages"], At(other["segments"], i)?["toolImages"]);
        if (body["attachmentMeta"]?["items"] is JsonArray items)
            for (int i = 0; i < items.Count; i++)
            {
                var peer = At(other["attachmentMeta"]?["items"], i);
                Field(items[i], peer, "originalUri");
                Artifacts(items[i]?["imageArtifacts"], peer?["imageArtifacts"]);
            }
        return changed;
    }

    private static string? ProjectBoundDetail(StoredMessage row, Func<string, string?> messageId,
        OutgoingFiles files, string? previous, bool targets)
    {
        if (previous == null)
            return ExportDetail(row, messageId, files.Map, targets);
        bool hasPaths = false;
        var raw = ExportDetail(row, messageId, path =>
        {
            hasPaths = true;
            return path;
        }, targets);
        if (raw == null) return null;
        if (!hasPaths)
        {
            // Keep the stored-wire parse boundary, including duplicate-key checks.
            _ = ReadDetail(previous);
            return raw;
        }
        var body = ReadDetail(raw);
        return MapMedia(body, ReadDetail(previous), files.Map) ? body.ToJsonString() : raw;
    }

    private bool RepairSyncMedia(SqliteTransaction tx, string id, string local, JsonObject mapped, IncomingFiles files)
    {
        using var cmd = Command(tx, "SELECT payload FROM messages WHERE id=$m AND conversation_id=$c",
            ("$m", local), ("$c", id));
        if (cmd.ExecuteScalar() is not string json) throw new InvalidDataException("Missing attachment owner.");
        var body = JsonNode.Parse(json)!.AsObject();
        bool embedded = body["attachmentMeta"] is JsonValue;
        bool legacy = body["segments"] == null && body["toolCallJson"] is JsonValue;
        if (embedded) body["attachmentMeta"] = Embedded(body["attachmentMeta"]!);
        if (legacy) body["segments"] = Embedded(body["toolCallJson"]!);
        if (!MapMedia(body, mapped, files.Repair)) return false;
        if (embedded) body["attachmentMeta"] = body["attachmentMeta"]?.ToJsonString();
        if (legacy)
        {
            body["toolCallJson"] = body["segments"]?.ToJsonString();
            body.Remove("segments");
        }
        Execute(tx, "UPDATE messages SET payload=$p WHERE id=$m AND conversation_id=$c",
            ("$p", body.ToJsonString()), ("$m", local), ("$c", id));
        return true;

        static JsonNode? Embedded(JsonNode field) => field.GetValue<string>() is { } text &&
            !string.IsNullOrWhiteSpace(text) ? JsonNode.Parse(text) : null;
    }
}
