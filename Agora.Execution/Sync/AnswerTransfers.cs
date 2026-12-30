using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Storage;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using Binding = Agora.Storage.SqliteConversationStore.AnswerBinding;

namespace Agora.Execution.Sync;

// Only local display code can publish a source. A request names an occurrence,
// never a filesystem path, URL or tool invocation.
internal sealed class AnswerTransfers(SqliteConversationStore store, string home, Func<string?> active)
{
    internal const int Picture = 1, Poster = 2, Video = 3;
    internal static int Limit(int kind) => kind switch
    {
        Picture => 20 << 20, Poster => 2 << 20, Video => 128 << 20, _ => throw Bad()
    };
    internal sealed record Pending(Binding Owner, int Kind, string Slot, TaskCompletionSource<string?> Done)
    {
        internal int Viewers;
        internal volatile bool Retired;
    }

    private readonly object gate = new();
    private readonly Dictionary<(Binding Owner, string Slot), Pending> requests = [];
    private long revision;

    internal Pending[] Page()
    {
        lock (gate) return requests.Values.OrderByDescending(p => p.Kind).Take(8).ToArray();
    }

    // A pause may be followed immediately by a resume of the same grant.
    // Late bytes still belong to the retired request, not its replacement.
    internal void Revoke(string? grant = null)
    {
        lock (gate)
        {
            revision++;
            foreach (var entry in requests.Values.Where(p => grant == null || grant == p.Owner.Root).ToArray())
            {
                entry.Retired = true;
                requests.Remove((entry.Owner, entry.Slot));
                entry.Done.TrySetResult(null);
            }
        }
    }

    private readonly string root = Path.Combine(home, "markdown-media");
    private static string Digest(string value) => Hex(Hash(Encoding.UTF8.GetBytes(value)));
    internal static string Slot(int kind, int index, string link) =>
        Digest($"{kind}\n{index}\n" + link.Trim().Trim('<','>').Replace("%20", " ").Replace('\\','/'));
    private string Receipt(string message, string slot, bool received) =>
        Path.Combine(root, (received ? "peer-" : "offer-") + Digest(message + "\n" + slot) + ".json");
    private sealed record Source(string Path, long Size, long Time, int Kind);
    private bool Safe(string file) => SqliteConversationStore.IsManagedAttachment(file, root) ||
        SqliteConversationStore.IsManagedAttachment(file, Path.Combine(home, "media"));

    private void Save(string message, string slot, int kind, string path, bool received)
    {
        if (!Safe(path)) return;
        var file = new FileInfo(path);
        if (file.Length <= 0 || file.Length > Limit(kind)) return;
        Directory.CreateDirectory(root);
        var dest = Receipt(message, slot, received);
        var json = JsonSerializer.Serialize(new Source(path, file.Length, file.LastWriteTimeUtc.Ticks, kind));
        if (File.Exists(dest) && File.ReadAllText(dest) == json) return;
        string temp = dest + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temp, json); File.Move(temp, dest, true); }
        finally { File.Delete(temp); }
    }

    private string? Read(string message, string slot, int kind, bool received)
    {
        var receipt = Receipt(message, slot, received);
        if (!Safe(receipt) || new FileInfo(receipt).Length > 8192) return null;
        var item = JsonSerializer.Deserialize<Source>(File.ReadAllText(receipt));
        if (item == null || item.Kind != kind || !Safe(item.Path)) return null;
        var file = new FileInfo(item.Path);
        return file.Length == item.Size && file.LastWriteTimeUtc.Ticks == item.Time &&
            file.Length > 0 && file.Length <= Limit(kind) ? item.Path : null;
    }

    internal void Publish(string message, string link, int kind, int index, string file)
    {
        try { Save(message, Slot(kind, index, link), kind, file, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal Task<string?> UserVideo(string message, int index, CancellationToken token, bool cachedOnly) =>
        Pull(message, "user-video", Video, index, token, userVideo: true, cachedOnly: cachedOnly);

    internal async Task<string?> Pull(string message, string link, int kind, int index, CancellationToken token,
        bool fallback = false, bool userVideo = false, bool cachedOnly = false)
    {
        var slot = Slot(kind, index, link);
        string? prior = Read(message, slot, kind, true);
        if (prior != null || cachedOnly) return prior;
        token.ThrowIfCancellationRequested();
        Pending work;
        long observed;
        lock (gate) observed = revision;
        if (active() is not { } pair || store.AnswerMediaBinding(pair, message, userVideo: userVideo) is not { } binding ||
            (!binding.Imported && !fallback) || (fallback && kind == Picture && binding.Imported)) return null;
        lock (gate)
        {
            if (observed != revision) return null;
            var key = (binding, slot);
            if (!requests.TryGetValue(key, out work!))
            {
                if (requests.Count >= 64) return null;
                work = new(binding, kind, slot, new(TaskCreationOptions.RunContinuationsAsynchronously));
                requests.Add(key, work);
            }
            work.Viewers++;
        }
        try { return await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(kind == Video ? 180 : 24), token); }
        catch (TimeoutException) { return null; }
        finally
        {
            lock (gate)
            {
                if (--work.Viewers == 0 && !work.Retired)
                {
                    work.Retired = true;
                    requests.Remove((work.Owner, work.Slot));
                }
            }
        }
    }

    internal bool Allowed(string pair, Binding owner) => active() == pair &&
        store.AnswerMediaBinding(pair, owner.Wire, owner.Root, owner.UserVideo) == owner;

    internal (Binding, SyncBlob)? Offer(string pair, string grant, string wire, string slot, int kind)
    {
        try
        {
            var owner = store.AnswerMediaBinding(pair, wire, grant);
            if (active() != pair || owner == null || owner.Imported ||
                store.ReadChatMessage(owner.Conversation, owner.Local)?.Message is not { } row ||
                !MarkdownMedia.OfferedOccurrence(row, home, slot, kind, out var historical)) return null;
            var path = historical ?? Read(owner.Local, slot, kind, false);
            if (path == null || !Safe(path) || new FileInfo(path).Length > Limit(kind)) return null;
            using var file = File.OpenRead(path);
            return (owner, new SyncBlob(Hex(SHA256.HashData(file)), file.Length, path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    internal string? Reuse(Pending item, string digest, long size)
    {
        string[] extensions = item.Kind == Video ? [".mp4"] : [".png", ".jpg", ".webp", ".gif", ".bmp"];
        foreach (var suffix in extensions)
        {
            var path = Path.Combine(root, "received-" + digest + suffix);
            if (!Safe(path) || new FileInfo(path).Length != size) continue;
            using var stream = File.OpenRead(path);
            if (Hex(SHA256.HashData(stream)) != digest) continue;
            lock (gate)
            {
                if (item.Retired) return null;
                Save(item.Owner.Local, item.Slot, item.Kind, path, true);
                return path;
            }
        }
        var attachment = store.RecentMedia(item.Owner.Root, digest);
        if (attachment == null || !SqliteConversationStore.IsManagedAttachment(attachment, Path.Combine(home, "media")))
            return null;
        using var source = File.OpenRead(attachment);
        if (source.Length != size || Hex(SHA256.HashData(source)) != digest) return null;
        return Accept(item, new SyncBlob(digest, size, attachment), copy: true);
    }

    internal string? Accept(Pending work, SyncBlob file, bool copy = false)
    {
        if (work.Retired) return null;
        Directory.CreateDirectory(root);
        string suffix;
        if (work.Kind == Video) suffix = ".mp4";
        else
        {
            using var input = File.OpenRead(file.Path);
            using var codec = SkiaSharp.SKCodec.Create(input);
            if (codec == null || (long)codec.Info.Width * codec.Info.Height > 32_000_000) return null;
            suffix = codec.EncodedFormat switch
            {
                SkiaSharp.SKEncodedImageFormat.Jpeg => ".jpg", SkiaSharp.SKEncodedImageFormat.Webp => ".webp",
                SkiaSharp.SKEncodedImageFormat.Png => ".png", SkiaSharp.SKEncodedImageFormat.Bmp => ".bmp",
                SkiaSharp.SKEncodedImageFormat.Gif => ".gif", _ => ""
            };
            if (suffix.Length == 0) return null;
        }
        var target = Path.Combine(root, "received-" + file.Hash + suffix);
        var staged = copy ? target + "." + Guid.NewGuid().ToString("N") : file.Path;
        try
        {
            if (copy) File.Copy(file.Path, staged);
            lock (gate)
            {
                if (work.Retired) return null;
                File.Move(staged, target, true);
                Save(work.Owner.Local, work.Slot, work.Kind, target, true);
                return target;
            }
        }
        finally { if (copy) File.Delete(staged); }
    }
}
