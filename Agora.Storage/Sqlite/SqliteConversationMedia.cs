using Microsoft.Data.Sqlite;
using System.Text.Json;
using static Agora.Storage.ConversationMediaReferences;
using static Agora.Storage.MediaPaths;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal sealed class MediaRetention(ConversationWriter session, DraftTransactions drafts)
{
    internal bool HasQueuedInput(string id) => queuedMedia.ContainsKey(id);
    internal void ForgetQueue(string id) => queuedMedia.Remove(id);

    internal string MediaDirectory => Path.Combine(Path.GetDirectoryName(session.Connection.DataSource)!, "media");

    private readonly Dictionary<string, HashSet<string>> queuedMedia = new(StringComparer.Ordinal);

    private readonly HashSet<string> activeImports = new(MediaComparer);

    private readonly HashSet<string> deferredImports = new(MediaComparer);

    // Queue admission consumes the durable draft before the new message is persisted.
    internal void SetQueuedMedia(string conversationId, IEnumerable<JsonObjectPayload> inputs, DraftConsumption? admission = null)
    {
        var paths = new HashSet<string>(MediaComparer);
        bool pending = false;
        foreach (var input in inputs)
        {
            pending = true;
            ReadMessageMedia(input.Element, paths);
        }
        lock (session.Gate)
        {
            // No deletion can interleave between transferring ownership of the
            // draft and protecting its files. A failed transaction publishes neither.
            if (admission != null) drafts.ConsumeComposerDraft(admission);
            // Text-only queued inputs also fence lifecycle operations.
            if (!pending) queuedMedia.Remove(conversationId);
            else queuedMedia[conversationId] = paths;
        }
    }

    // A call frame never belongs to a composer draft. A rejected send or a discarded queue
    // entry can release it, but only after the normal graph, queue and draft reference check.
    internal void ReleaseVoiceFrame(string path)
    {
        string? id = Path.GetFileName(Path.GetDirectoryName(path));
        if (!Guid.TryParseExact(id, "N", out _) ||
            !MediaComparer.Equals(path, Path.Combine(MediaDirectory, "drafts", id, "ready.jpg"))) return;
        lock (session.Gate) ReclaimMedia(new HashSet<string>(MediaComparer) { path });
    }

    internal void BeginDraftPreparation(string source)
    {
        lock (session.Gate) activeImports.Add(source);
    }

    internal void EndDraftPreparation(string source)
    {
        lock (session.Gate)
        {
            activeImports.Remove(source);
            if (deferredImports.Remove(source)) ReclaimMedia(new HashSet<string>(MediaComparer) { source });
        }
    }

    // A remote send has no desktop draft. Recheck the entire import against
    // the admitted graph and mailbox once, including partial failures.
    internal void EndRemotePreparation(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0) return;
        lock (session.Gate)
        {
            var unused = new HashSet<string>(MediaComparer);
            foreach (var source in sources)
            {
                if (!activeImports.Remove(source)) continue;
                deferredImports.Remove(source);
                unused.Add(source);
            }
            ReclaimMedia(unused);
        }
    }

    private static void ReadDraftMedia(ComposerDraft draft, HashSet<string> paths)
    {
        foreach (var item in draft.Attachments)
        {
            AddPath(paths, item.StagedPath);
            AddPath(paths, item.Path);
            foreach (string path in item.Artifacts ?? []) AddPath(paths, path);
            foreach (string path in item.Previews ?? []) AddPath(paths, path);
        }
    }

    internal HashSet<string> RemoveDrafts(SqliteTransaction transaction, HashSet<string> ids)
    {
        var owners = new List<string>();
        using (var lookup = Command(transaction, "SELECT owner FROM composer_drafts"))
        using (var reader = lookup.ExecuteReader())
            while (reader.Read())
                if (DraftTransactions.OwnedDraft(reader.GetString(0), ids)) owners.Add(reader.GetString(0));

        var paths = new HashSet<string>(MediaComparer);
        foreach (string owner in owners)
        {
            ReadDraftMedia(drafts.ReadComposerDraft(transaction, owner), paths);
            Execute(transaction, "DELETE FROM composer_drafts WHERE owner=$owner", ("$owner", owner));
        }
        return paths;
    }

    internal static void CollectMedia(SqliteTransaction transaction, HashSet<string> paths, string? conversation = null)
    {
        foreach (string table in new[] { "messages", "conversations", "runs" })
        {
            string query = "SELECT payload FROM " + table;
            if (conversation != null) query += table == "conversations" ? " WHERE id=$id" : " WHERE conversation_id=$id";
            using var command = conversation == null ? Command(transaction, query) : Command(transaction, query, ("$id", conversation));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                using var json = JsonDocument.Parse(reader.GetString(0));
                ReadMessageMedia(json.RootElement, paths);
            }
        }
    }

    // A second immediate transaction prevents any writer from introducing a new
    // reference between rechecking the committed graph and reclaiming a file.
    internal void ReclaimMedia(HashSet<string> candidates)
    {
        if (candidates.Count == 0) return;
        try
        {
            using var guard = session.Connection.BeginTransaction();
            var retained = new HashSet<string>(MediaComparer);
            CollectMedia(guard, retained);
            using (var lookup = Command(guard, "SELECT payload FROM composer_drafts"))
            using (var reader = lookup.ExecuteReader())
                while (reader.Read())
                {
                    var draft = JsonSerializer.Deserialize<ComposerDraft>(reader.GetString(0));
                    if (draft?.Attachments == null || draft.Attachments.Any(a => a == null)) return;
                    ReadDraftMedia(draft, retained);
                }
            foreach (var queue in queuedMedia.Values) retained.UnionWith(queue);
            var root = MediaDirectory;
            var files = MediaSizes(root, CancellationToken.None);
            candidates.IntersectWith(files.Keys);
            foreach (string source in activeImports)
            {
                if (candidates.Contains(source)) deferredImports.Add(source);
                retained.Add(source);
            }
            // An app-generated draft folder also contains source and preview files
            // that are no longer named in the sent message. Protect it as a unit.
            string? DraftFolder(string path)
            {
                string prefix = Path.Combine(root, "drafts") + Path.DirectorySeparatorChar;
                if (path.Length <= prefix.Length + 33 || !MediaComparer.Equals(prefix, path[..prefix.Length])
                    || path[prefix.Length + 32] != Path.DirectorySeparatorChar
                    || !Guid.TryParseExact(path.AsSpan(prefix.Length, 32), "N", out _)) return null;
                return path[..(prefix.Length + 32)];
            }
            var folders = candidates.Select(DraftFolder).OfType<string>().ToHashSet(MediaComparer);
            var protectedFolders = retained.Select(DraftFolder).OfType<string>().ToHashSet(MediaComparer);
            foreach (var path in files.Keys)
            {
                if (DraftFolder(path) is not { } folder || !folders.Contains(folder)) continue;
                if (protectedFolders.Contains(folder)) candidates.Remove(path);
                else if (IsGeneratedDraftFile(folder, path)) candidates.Add(path);
            }
            candidates.ExceptWith(retained);
            foreach (var path in candidates)
            {
                try
                {
                    // Re-check the directory chain after enumeration. Never traverse a link.
                    if (IsManagedFile(path, root)) File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ReportCleanupError(error); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            // A post-commit failure must never turn a committed deletion into a retry.
            ReportCleanupError(error);
        }
    }
}
