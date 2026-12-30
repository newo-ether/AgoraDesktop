namespace Agora.Storage;

internal static class MediaPaths
{
    internal static readonly StringComparer MediaComparer =
        HostFileSystem.Comparer;

    internal static void CheckMedia(bool valid)
    {
        if (!valid) throw new InvalidDataException("Missing, invalid or unavailable sync attachment.");
    }

    internal static void CheckMediaPath(string path, string root)
    {
        // Do not resolve a UNC resource or any file outside the app's managed directory.
        CheckMedia(Path.IsPathFullyQualified(path) && path.Length > root.Length + 1 &&
            MediaComparer.Equals(path[..root.Length], root) && Path.EndsInDirectorySeparator(path[..(root.Length + 1)]) &&
            !path[(root.Length + 1)..].Contains(':') && MediaComparer.Equals(Path.GetFullPath(path), path));
        for (var dir = new FileInfo(path).Directory; dir != null; dir = dir.Parent)
            CheckMedia(!dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
        CheckMedia(IsManagedFile(path, root));
    }

    internal static bool IsManagedAttachment(string path, string root)
    {
        try { CheckMediaPath(path, root); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsManagedFile(string path, string root)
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

    internal static void ReportCleanupError(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("Media cleanup skipped: {0}", error.GetType().Name);

    internal static bool IsGeneratedDraftFile(string folder, string path)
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
