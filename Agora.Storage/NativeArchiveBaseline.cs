using System.Text.Json;

namespace Agora.Storage;

// Validation holds the baseline open until it is copied into the unpublished output.
internal sealed class NativeArchiveBaseline : IDisposable
{
    private readonly NativeArchive archive;
    private readonly Dictionary<string, Item> items = new(StringComparer.Ordinal);
    internal sealed record Item(long Watermark, string Entry, string[] Media, JsonElement[] Loops);
    private readonly string path;
    private NativeArchiveBaseline(NativeArchive archive, string path)
    {
        this.archive = archive; this.path = path;
        if (archive.Version != 6 || !archive.Categories.Contains("conversations") ||
            !archive.ReadObject("manifest.json").TryGetProperty("incremental_baseline", out var revision) || revision.GetInt32() != 1)
            throw new InvalidDataException("Baseline format is not reusable.");
        var names = archive.Names.ToHashSet(StringComparer.Ordinal);
        foreach (var row in archive.ReadObject("conv/index.json").GetProperty("conversations").EnumerateArray())
        {
            string id = row.GetProperty("id").GetString()!;
            string entry = row.GetProperty("entry").GetString()!;
            var media = row.GetProperty("mediaEntries").EnumerateArray().Select(value => value.GetString() ??
                throw new InvalidDataException("Missing baseline media name.")).ToArray();
            if (entry != NativeArchive.ConversationEntry(id) || media.Any(name => !(name.StartsWith("media/", StringComparison.Ordinal) || name.StartsWith("images/", StringComparison.Ordinal) || name.StartsWith("videos/", StringComparison.Ordinal)) || !names.Contains(name)))
                throw new InvalidDataException("Invalid baseline media references.");
            long watermark = row.GetProperty("dataChangedAt").GetInt64();
            using var stream = archive.Open(entry);
            var records = NativeJsonRecords.Read(stream);
            JsonElement header = default; var loops = new List<JsonElement>();
            foreach (var record in records)
                if (record.Array == "conversations") header = record.Value; else if (record.Array == "loops") loops.Add(record.Value);
            if (header.GetProperty("dataChangedAt").GetInt64() != watermark)
                throw new InvalidDataException("Baseline watermark does not match its conversation.");
            items.Add(id, new(watermark, entry, media, loops.ToArray()));
        }
    }
    public Item? Reusable(StoredConversation conversation)
    {
        if (!items.TryGetValue(conversation.Id, out var item) || item.Watermark != conversation.DataChangedAt) return null;
        var loops = conversation.Payload.Element.TryGetProperty("agoraDesktopArchivedLoops", out var values)
            ? values.EnumerateArray().ToArray() : [];
        return item.Loops.Length == loops.Length && item.Loops.Zip(loops).All(pair => JsonElement.DeepEquals(pair.First, pair.Second)) ? item : null;
    }
    public static NativeArchiveBaseline? Open(string? path, CancellationToken token)
    {
        if (path is null) return null;
        NativeArchive? archive = null;
        try { archive = new NativeArchive(path, token); return new NativeArchiveBaseline(archive, path); }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException
            or KeyNotFoundException or UnauthorizedAccessException or OverflowException)
        { archive?.Dispose(); return null; }
    }
    public void Assemble(string delta, string output, IReadOnlySet<string> retained, CancellationToken token) =>
        NativeIncrementalZip.Assemble(path, delta, output, retained, token);
    public void Dispose() => archive.Dispose();
}
