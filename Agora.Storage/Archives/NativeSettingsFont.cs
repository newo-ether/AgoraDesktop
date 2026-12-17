namespace Agora.Storage;

// Font bytes remain inert; this owner only preserves the dedicated archive resource.
public sealed class NativeSettingsFont : IDisposable
{
    private const long Limit = 64L * 1024 * 1024;
    public string Path { get; }
    private bool published;
    private NativeSettingsFont(string path) => Path = path;

    public static void Validate(NativeArchive archive)
    {
        if (archive.EntryLength("custom_font/font") is > Limit) throw new InvalidDataException("Custom font exceeds 64 MiB.");
    }

    public static NativeSettingsFont? Stage(NativeArchive archive, string root, CancellationToken token)
    {
        Validate(archive);
        if (archive.EntryLength("custom_font/font") is null) return null;
        string directory = System.IO.Path.Combine(root, "portable-fonts");
        Directory.CreateDirectory(directory);
        if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Portable font directory cannot be a link.");
        if (new DriveInfo(System.IO.Path.GetPathRoot(directory)!).AvailableFreeSpace < archive.EntryLength("custom_font/font")!.Value)
            throw new IOException("Insufficient space for custom font.");
        var result = new NativeSettingsFont(System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".font"));
        try
        {
            using var input = archive.Open("custom_font/font");
            using var output = new FileStream(result.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Copy(input, output, token, result.Path); output.Flush(true);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static string? Capture(string? path, string root)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string directory = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "portable-fonts"));
        if (!File.Exists(path)) return null;
        if (!string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)), directory, StringComparison.OrdinalIgnoreCase) ||
            new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Custom font is not an owned portable resource.");
        if (new FileInfo(path).Length > Limit) throw new InvalidDataException("Custom font exceeds 64 MiB.");
        return path;
    }

    public static void Copy(Stream input, Stream output, CancellationToken token, string? destination = null)
    {
        byte[] buffer = new byte[65536]; long length = 0; int read;
        while ((read = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested(); length = checked(length + read);
            if (length > Limit) throw new InvalidDataException("Custom font exceeds 64 MiB.");
            if (destination is not null && new DriveInfo(System.IO.Path.GetPathRoot(destination)!).AvailableFreeSpace < read)
                throw new IOException("Insufficient space for custom font.");
            output.Write(buffer, 0, read);
        }
    }
    public void Publish() => published = true;
    public void Dispose() { if (!published && File.Exists(Path)) File.Delete(Path); }
}
