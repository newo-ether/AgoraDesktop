using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private static readonly StringComparer MediaComparer =
        HostFileSystem.Comparer;
    private string MediaDirectory => Path.Combine(Path.GetDirectoryName(connection.DataSource)!, "media");
    private readonly Dictionary<string, HashSet<string>> queuedMedia = new(StringComparer.Ordinal);
    private readonly HashSet<string> activeImports = new(MediaComparer);
    private readonly HashSet<string> deferredImports = new(MediaComparer);

    // Queue admission consumes the durable draft before the new message is persisted.
    public void SetQueuedMedia(string conversationId, IEnumerable<JsonObjectPayload> inputs, DraftConsumption? admission = null)
    {
        var paths = new HashSet<string>(MediaComparer);
        bool pending = false;
        foreach (var input in inputs)
        {
            pending = true;
            ReadMessageMedia(input.Element, paths);
        }
        lock (gate)
        {
            // No deletion can interleave between transferring ownership of the
            // draft and protecting its files. A failed transaction publishes neither.
            if (admission != null) ConsumeComposerDraft(admission);
            // Text-only queued inputs also fence lifecycle operations.
            if (!pending) queuedMedia.Remove(conversationId);
            else queuedMedia[conversationId] = paths;
        }
    }

    // A call frame never belongs to a composer draft. A rejected send or a discarded queue
    // entry can release it, but only after the normal graph, queue and draft reference check.
    public void ReleaseVoiceFrame(string path)
    {
        string? id = Path.GetFileName(Path.GetDirectoryName(path));
        if (!Guid.TryParseExact(id, "N", out _) ||
            !MediaComparer.Equals(path, Path.Combine(MediaDirectory, "drafts", id, "ready.jpg"))) return;
        lock (gate) ReclaimMedia(new HashSet<string>(MediaComparer) { path });
    }

    public void BeginDraftPreparation(string source)
    {
        lock (gate) activeImports.Add(source);
    }

    public void EndDraftPreparation(string source)
    {
        lock (gate)
        {
            activeImports.Remove(source);
            if (deferredImports.Remove(source)) ReclaimMedia(new HashSet<string>(MediaComparer) { source });
        }
    }

    // A remote send has no desktop draft. Recheck the entire import against
    // the admitted graph and mailbox once, including partial failures.
    public void EndRemotePreparation(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0) return;
        lock (gate)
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

    private static void AddPath(HashSet<string> paths, string? path)
    {
        if (path is not null && Path.IsPathFullyQualified(path))
            paths.Add(path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
    }

    private static void AddToolImage(HashSet<string> paths, string? source, bool preview)
    {
        AddPath(paths, source);
        // Generated previews have an app-owned twin with the same generated name.
        if (preview && Path.GetDirectoryName(source) is { } folder && Path.GetFileName(folder) == "tool-media"
            && Guid.TryParseExact(Path.GetFileNameWithoutExtension(source), "N", out _)
            && Path.GetDirectoryName(folder) is { } root)
            AddPath(paths, Path.Combine(root, "generated", Path.GetFileName(source)!));
    }

    private static void ReadMessageMedia(JsonElement payload, HashSet<string> paths, string scope = "row")
    {
        // Only typed attachment fields establish ownership. Arbitrary tool arguments,
        // user text and remote URLs must never become deletion candidates.
        static void Visit(JsonElement node, HashSet<string> paths, string scope)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in node.EnumerateArray()) Visit(item, paths, scope);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;
            foreach (var field in node.EnumerateObject())
            {
                var value = field.Value;
                switch (scope, field.Name)
                {
                    case ("row", "images") or ("draftAttachments", "processedFrames" or "preRenderedPaths")
                        when value.ValueKind == JsonValueKind.Array:
                        foreach (var image in value.EnumerateArray())
                            if (image.ValueKind == JsonValueKind.String) AddPath(paths, image.GetString());
                        break;
                    case ("segments" or "toolCallJson", "toolImages") when value.ValueKind == JsonValueKind.Array:
                        foreach (var image in value.EnumerateArray())
                        {
                            if (image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("path", out var path)
                                || path.ValueKind != JsonValueKind.String) continue;
                            AddToolImage(paths, path.GetString(), image.TryGetProperty("previewOnly", out var preview)
                                && preview.ValueKind == JsonValueKind.True);
                        }
                        break;
                    case ("items", "originalUri") or ("imageArtifacts", "path") or ("draftAttachments", "localPath" or "uri")
                        when value.ValueKind == JsonValueKind.String:
                        AddPath(paths, value.GetString());
                        break;
                    case ("row", "attachmentMeta" or "toolCallJson" or "draftAttachments")
                        when value.ValueKind == JsonValueKind.String:
                        try
                        {
                            using var embedded = JsonDocument.Parse(value.GetString()!);
                            Visit(embedded.RootElement, paths, field.Name);
                        }
                        catch (JsonException) { /* Legacy text without structured attachment references. */ }
                        break;
                    case ("row", "segments" or "attachmentMeta" or "draftAttachments" or "toolCallJson"):
                    case ("attachmentMeta", "items"):
                    case ("items", "imageArtifacts"):
                        Visit(value, paths, field.Name);
                        break;
                }
            }
        }
        Visit(payload, paths, scope);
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

    private static bool OwnedDraft(string owner, HashSet<string> ids)
    {
        if (owner == "new-chat") return false;
        if (ids.Contains(owner)) return true;
        // WebBrowserSession: web-{SHA256 session hex}-{conversationId or draft}.
        return owner.Length > 69 && owner.StartsWith("web-", StringComparison.Ordinal) && owner[68] == '-'
            && !owner.AsSpan(4, 64).ContainsAnyExcept("0123456789ABCDEF") && owner[69..] != "draft"
            && ids.Contains(owner[69..]);
    }

    private HashSet<string> RemoveDrafts(SqliteTransaction transaction, HashSet<string> ids)
    {
        var owners = new List<string>();
        using (var lookup = Command(transaction, "SELECT owner FROM composer_drafts"))
        using (var reader = lookup.ExecuteReader())
            while (reader.Read())
                if (OwnedDraft(reader.GetString(0), ids)) owners.Add(reader.GetString(0));

        var paths = new HashSet<string>(MediaComparer);
        foreach (string owner in owners)
        {
            ReadDraftMedia(ReadComposerDraft(transaction, owner), paths);
            Execute(transaction, "DELETE FROM composer_drafts WHERE owner=$owner", ("$owner", owner));
        }
        return paths;
    }

    private void CollectMedia(SqliteTransaction transaction, HashSet<string> paths, string? conversation = null)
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
    private void ReclaimMedia(HashSet<string> candidates)
    {
        if (candidates.Count == 0) return;
        try
        {
            using var guard = connection.BeginTransaction();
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
            var files = MediaSizes(CancellationToken.None);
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

    public static bool IsManagedAttachment(string path, string root)
    {
        try { CheckMediaPath(path, root); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsManagedFile(string path, string root)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        for (var folder = file.Directory; folder != null; folder = folder.Parent)
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (MediaComparer.Equals(folder.FullName, root)) return true;
        }
        return false;
    }

    private static void ReportCleanupError(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("Media cleanup skipped: {0}", error.GetType().Name);

    private static bool IsGeneratedDraftFile(string folder, string path)
    {
        string? parent = Path.GetDirectoryName(path);
        string name = Path.GetFileNameWithoutExtension(path);
        if (MediaComparer.Equals(parent, folder)) return name is "source" or "ready";
        string? subfolder = Path.GetFileName(parent);
        return subfolder != null && MediaComparer.Equals(Path.GetDirectoryName(parent), folder)
            && subfolder.StartsWith("prepared-", StringComparison.Ordinal)
            && Guid.TryParseExact(subfolder.AsSpan(9), "N", out _)
            && (name.StartsWith("page-", StringComparison.Ordinal) || name.StartsWith("frame-", StringComparison.Ordinal));
    }
}
