using System.Security.Cryptography;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private const int SyncFileLimit = 128 * 1024 * 1024;
    private const int SyncTotalLimit = 512 * 1024 * 1024;
    private const string MediaPrefix = "agora-media:";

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
    private SyncMediaIndex PrepareSyncMedia(string pair, string? root, string? id, bool upgrading = false)
    {
        IReadOnlyList<StoredMessage> rows;
        SyncMediaIndex media;
        lock (gate)
        {
            media = new SyncMediaIndex(MediaDirectory);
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
            if (ReadRuns(tx, id!).Any(run => run.IsLive))
                throw new SyncUnavailableException("Wait for generation to finish before sharing.", "busy");
            rows = ReadMessages(tx, id!);
        }
        foreach (var row in rows) ExportDetail(row, key => key, media.Index);
        return media;
    }

    private sealed class SyncMediaIndex(string directory)
    {
        private readonly Dictionary<string, (SyncBlob File, DateTime Modified)> entries = new(MediaComparer);
        private readonly Dictionary<string, SyncBlob> digests = new(StringComparer.Ordinal);
        private long bytes;
        public string Directory { get; } = directory;

        public string Index(string path)
        {
            if (entries.TryGetValue(path, out var existing)) return MediaPrefix + existing.File.Hash;
            var file = InspectMedia(path, Directory);
            Add(file);
            return MediaPrefix + file.Hash;
        }

        public void Add(SyncBlob blob)
        {
            entries.Add(blob.Path, (blob, File.GetLastWriteTimeUtc(blob.Path)));
            if (!digests.TryAdd(blob.Hash, blob)) return;
            bytes += blob.Size;
            CheckMedia(digests.Count <= 1024 && bytes <= SyncTotalLimit);
        }

        public string? Existing(SyncBlob blob) =>
            digests.TryGetValue(blob.Hash, out var file) && file.Size == blob.Size ? file.Path : null;

        public SyncBlob Resolve(string path)
        {
            CheckMedia(entries.TryGetValue(path, out var entry));
            CheckMediaPath(path, Directory);
            var file = new FileInfo(path);
            CheckMedia(file.Length == entry.File.Size && file.LastWriteTimeUtc == entry.Modified);
            return entry.File;
        }
    }

    private sealed class OutgoingFiles(SyncMediaIndex media)
    {
        private readonly Dictionary<string, SyncBlob> files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SyncBlob> paths = new(MediaComparer);
        private long total;
        public IReadOnlyList<SyncBlob>? Manifest => files.Count == 0 ? null :
            files.Values.OrderBy(file => file.Hash, StringComparer.Ordinal).ToArray();

        public string Map(string path)
        {
            if (!paths.TryGetValue(path, out var file))
            {
                file = media.Resolve(path);
                paths.Add(path, file);
                if (files.TryAdd(file.Hash, file))
                {
                    total += file.Size;
                    CheckMedia(files.Count <= 1024 && total <= SyncTotalLimit);
                }
            }
            return MediaPrefix + file.Hash;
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
                CheckMedia(chat.Full && file.Size is >= 0 and <= SyncFileLimit && offered.TryAdd(file.Hash, file));
                total += file.Size;
                CheckMedia(total <= SyncTotalLimit && offered.Count <= 1024);
            }
        }

        internal void Prepare()
        {
            foreach (var blob in offered.Values)
                local.Add(blob.Hash, media.Existing(blob) ?? Copy(blob));
        }

        internal string Resolve(string reference, bool keep)
        {
            CheckMedia(reference.StartsWith(MediaPrefix, StringComparison.Ordinal));
            var hash = reference[MediaPrefix.Length..];
            CheckSyncId(hash);
            if (!local.TryGetValue(hash, out var path)) throw new InvalidDataException("Undeclared attachment.");
            used.Add(hash);
            if (keep) retained.Add(path);
            return path;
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
        internal void Published() => created.RemoveAll(retained.Contains);
        public void Dispose()
        {
            foreach (var path in created)
                try { if (IsManagedFile(path, media.Directory)) File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ReportCleanupError(e); }
        }
    }
}
