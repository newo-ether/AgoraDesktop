using System.IO.Compression;
using static Agora.Execution.FiloManagement.FiloPackage;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution.FiloManagement;

// A package always comes from the app's resources, an authenticated release download,
// or an existing installation under Program Files. There is no arbitrary ZIP picker.
internal sealed class WindowsFiloArchive
{
    private const int MaxExpanded = 256 << 20;
    private const int MaxManifest = 1 << 20;
    private static readonly string[] Required = [
        "Install-Filo.ps1", "scripts/install.ps1", "scripts/windows/Uninstall-Transaction.ps1",
        "tools/filo.exe", "tools/filo-codex-shim.exe", "tools/nssm.exe", "tools/FiloBackground.exe"
    ];

    internal sealed record Manifest(string Revision, bool Modified, int ManagementVersion,
        HashSet<string> Ancestors, Dictionary<string, string> Files)
    {
        internal bool Managed => !Modified && ManagementVersion == 1;
    }

    private WindowsFiloArchive(byte[] zip, Manifest manifest, string digest)
        => (Archive, Identity, Digest) = (zip, manifest, digest);

    internal byte[] Archive { get; }
    internal Manifest Identity { get; }
    internal string Digest { get; }

    private static string Normalize(string entry)
    {
        string name = entry.Replace('\\', '/');
        if (name.Length is 0 or > 220 || name.Split('/').Any(part =>
                !Regex.IsMatch(part, @"\A[A-Za-z0-9._-]+\z") || part.EndsWith('.') ||
                Regex.IsMatch(part, @"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|\z)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("Invalid Filo package entry.");
        return name;
    }

    internal static Manifest ReadManifest(Stream input)
    {
        using var data = JsonDocument.Parse(ReadBounded(input, MaxManifest));
        var root = data.RootElement;
        var revision = root.GetProperty("revision").GetString();
        if (!IsRevision(revision)) throw new InvalidDataException("Invalid Filo revision.");
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("ancestors", out var history))
        {
            if (history.GetArrayLength() > 256) throw new InvalidDataException();
            foreach (var entry in history.EnumerateArray())
            {
                string? ancestor = entry.GetString();
                if (!IsRevision(ancestor) || revision == ancestor || !ancestors.Add(ancestor!))
                    throw new InvalidDataException("Invalid Filo ancestry.");
            }
        }
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in root.GetProperty("files").EnumerateArray())
        {
            var path = Normalize(file.GetProperty("path").GetString() ?? "");
            var digest = file.GetProperty("sha256").GetString() ?? "";
            if (files.Count >= 511 || path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != 64 || !digest.All(char.IsAsciiHexDigit) || !files.TryAdd(path, digest))
                throw new InvalidDataException("Invalid Filo inventory.");
        }
        if (!Required.All(files.ContainsKey)) throw new InvalidDataException("Incomplete Filo package.");
        return new(revision!, root.TryGetProperty("sourceModified", out var dirty) && dirty.GetBoolean(),
            root.TryGetProperty("managementVersion", out var version) ? version.GetInt32() : 0, ancestors, files);
    }

    // The private resource is a little-endian ZIP length, SHA-256 of the ZIP, then one Brotli stream.
    internal static WindowsFiloArchive Unpack(ReadOnlySpan<byte> resource)
    {
        const int header = sizeof(int) + SHA256.HashSizeInBytes;
        if (resource.Length <= header || resource.Length > MaxArchive) throw new InvalidDataException();
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(resource);
        if (length is <= 0 or > MaxArchive) throw new InvalidDataException();
        byte[] zip = new byte[length];
        using var decoder = new BrotliDecoder();
        var status = decoder.Decompress(resource[header..], zip, out int consumed, out int written);
        if (status != System.Buffers.OperationStatus.Done || consumed != resource.Length - header || written != length)
            throw new InvalidDataException("Invalid packed Filo resource.");
        return Verify(zip, Convert.ToHexString(resource[sizeof(int)..header]));
    }

    internal static WindowsFiloArchive Verify(byte[] bytes, string? expected = null)
    {
        if (bytes.Length is 0 or > MaxArchive) throw new InvalidDataException();
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        if (expected != null && !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Filo ZIP checksum mismatch.");

        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count is 0 or > 512) throw new InvalidDataException();
        long remaining = MaxExpanded;
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        string? folder = null;
        foreach (var entry in archive.Entries)
        {
            var path = Normalize(entry.FullName);
            int slash = path.IndexOf('/');
            if (slash < 1 || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                entry.Length > remaining || !entries.TryAdd(path[(slash + 1)..], entry))
                throw new InvalidDataException("Invalid Filo archive layout.");
            folder ??= path[..slash];
            if (folder != path[..slash]) throw new InvalidDataException("Multiple package roots.");
            remaining -= entry.Length;
        }
        if (!entries.Remove("manifest.json", out var manifest)) throw new InvalidDataException();
        using var content = manifest.Open();
        var identity = ReadManifest(content);
        if (folder != "filo-windows-" + identity.Revision || identity.Files.Count != entries.Count)
            throw new InvalidDataException("Filo package identity mismatch.");
        foreach (var (path, hash) in identity.Files)
        {
            if (!entries.TryGetValue(path, out var entry)) throw new InvalidDataException();
            using var source = entry.Open();
            if (!hash.Equals(Hash(source, entry.Length), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Filo file checksum mismatch.");
        }
        return new(bytes, identity, digest);
    }

    private static string Hash(Stream stream, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int count;
        while ((count = stream.Read(buffer)) > 0)
        {
            if ((length -= count) < 0) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
        }
        if (length != 0) throw new EndOfStreamException();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // The installed layout renames tools to bin. Reassemble only manifest entries,
    // never backup executables, local registration data or user files.
    internal static WindowsFiloArchive Installed(string root, string expectedRevision)
    {
        using var manifest = OpenInstalled(root, "manifest.json");
        var info = ReadManifest(manifest);
        if (!info.Managed || info.Revision != expectedRevision) throw new InvalidDataException();
        manifest.Position = 0;
        using var data = new MemoryStream();
        using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            long remaining = MaxExpanded;
            void Add(string path, FileStream file)
            {
                if ((remaining -= file.Length) < 0) throw new InvalidDataException();
                var entry = archive.CreateEntry($"filo-windows-{info.Revision}/{path}", CompressionLevel.Fastest);
                using var output = entry.Open();
                file.CopyTo(output);
                if (data.Length > MaxArchive) throw new InvalidDataException();
            }
            Add("manifest.json", manifest);
            foreach (string path in info.Files.Keys)
            {
                string name = path.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)
                    ? "bin/" + path[6..] : path;
                using var file = OpenInstalled(root, name);
                Add(path, file);
            }
        }
        return Verify(data.ToArray());
    }

    private static FileStream OpenInstalled(string root, string name)
    {
        string path = root;
        foreach (string part in Normalize(name).Split('/').Prepend(""))
        {
            path = Path.Combine(path, part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unexpected link in Filo directory.");
        }
        return File.OpenRead(path);
    }
}
