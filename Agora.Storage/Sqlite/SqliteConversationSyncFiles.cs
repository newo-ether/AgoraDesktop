using Agora.Runtime.Sync;
using System.Security.Cryptography;
using static Agora.Storage.MediaPaths;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncProjectionCache;

namespace Agora.Storage;

// Bounded display hints, accessed only under the writer gate. The caller must
// verify containment and hash again before using a path.
internal sealed class PublishedSyncMedia
{
    private const int Capacity = 256;
    private readonly Dictionary<(string Root, string Hash), string> entries = [];

    internal string? Find(string root, string hash) => entries.GetValueOrDefault((root, hash));

    internal void Remember(string root, string hash, string path)
    {
        if (entries.Count >= Capacity) entries.Remove(entries.Keys.First());
        entries[(root, hash)] = path;
    }
}

internal static class SyncMediaFiles
{
    private const int SyncTotalLimit = 512 * 1024 * 1024;

    private const string MediaPrefix = "agora-media:";

    internal static string MediaHash(string reference)
    {
        CheckMedia(reference.StartsWith(MediaPrefix, StringComparison.Ordinal));
        var hash = reference[MediaPrefix.Length..];
        CheckSyncId(hash);
        return hash;
    }

    private static SyncBlob InspectMedia(string path, string directory)
    {
        CheckMediaPath(path, directory);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckMedia(input.Length is >= 0 and <= SyncFileLimit);
        var hash = Convert.ToHexStringLower(SHA256.HashData(input));
        return new(hash, input.Length, path);
    }

    internal sealed class SyncMediaIndex(string directory, bool allowPending)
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

    internal sealed class OutgoingFiles(SyncMediaIndex media, Dictionary<string, long>? sizes = null)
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

    internal sealed class IncomingFiles : IDisposable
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
        internal void Published(PublishedSyncMedia recentMedia, string root)
        {
            created.RemoveAll(retained.Contains);
            foreach (var (hash, path) in local)
            {
                if (!retained.Contains(path)) continue;
                recentMedia.Remember(root, hash, path);
            }
        }
        public void Dispose()
        {
            foreach (var path in created)
                try { if (IsManagedFile(path, media.Directory)) File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ReportCleanupError(e); }
        }
    }
}
