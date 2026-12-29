using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Only automatic exports with a local receipt are eligible. A folder can also contain
// manual exports, older installations and another device's backups with identical prefixes.
internal sealed class BackupRetention
{
    internal sealed record Receipt(string Name, long Size, long LastWrite);
    private sealed record History(string Directory, Receipt[] Files);
    private const string Setting = "desktopBackupHistory";
    private readonly History history;
    private readonly int count;

    private BackupRetention(History history, int count)
    {
        this.history = history;
        this.count = count;
    }

    // The ledger is newest first in publication order, even when the system clock moves.
    internal IEnumerable<Receipt> Excess => history.Files.Skip(count).Reverse();

    // Incomplete exports must not silently become the source of a later "complete" backup.
    internal static string? LatestComplete(JsonElement settings, string directory) =>
        Previous(settings, directory).Select(entry => Path.Combine(directory, entry.Name)).FirstOrDefault();

    private static IEnumerable<Receipt> Previous(JsonElement settings, string directory)
    {
        if (!settings.TryGetProperty(Setting, out var value)) return [];
        History? previous;
        try { previous = value.Deserialize<History>(); }
        catch (JsonException) { return []; } // Start fresh without claiming any older files.
        if (previous?.Directory != directory || previous.Files is null) return [];
        return previous.Files.Where(entry => entry?.Name != null && Matches(directory, entry));
    }

    internal static BackupRetention Prepare(JsonElement settings, string destination, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var latest = new FileInfo(destination);
        string directory = latest.DirectoryName!;
        var receipts = new List<Receipt> { new(latest.Name, latest.Length, latest.LastWriteTimeUtc.Ticks) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { latest.Name };
        foreach (var entry in Previous(settings, directory))
            if (seen.Add(entry.Name)) receipts.Add(entry);
        return new(new(directory, [.. receipts]), count);
    }

    // Commit receipts with the last-success timestamp before deleting anything. Stale entries
    // from successful deletes disappear on the next pass. Interrupted cleanup is retryable.
    internal void Record(JsonObject settings) => settings[Setting] = JsonSerializer.SerializeToNode(history);

    internal void DeleteIfUnchanged(Receipt candidate)
    {
        for (DirectoryInfo? folder = new(history.Directory); folder != null; folder = folder.Parent)
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Backup directory changed.");
        if (!Matches(history.Directory, history.Files[0])) throw new IOException("New backup changed.");
        if (Matches(history.Directory, candidate)) File.Delete(Path.Combine(history.Directory, candidate.Name));
    }

    private static bool Matches(string directory, Receipt entry)
    {
        string name = entry.Name;
        const string extension = ".agora";
        int separator = name.LastIndexOf('_');
        if (!name.StartsWith("Agora_backup_", StringComparison.Ordinal) ||
            !name.EndsWith(extension, StringComparison.Ordinal) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            !Guid.TryParseExact(name[(separator + 1)..^extension.Length], "N", out _)) return false;
        var file = new FileInfo(Path.Combine(directory, name));
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
            file.Length == entry.Size && file.LastWriteTimeUtc.Ticks == entry.LastWrite;
    }
}
