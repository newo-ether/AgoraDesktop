using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using static Agora.Execution.LinuxFileSystem;

namespace AgoraDesktop;

// A portable payload has the same inventory as a user install. Never follow
// links, run files from the inventory, or sweep unrelated files on upgrade.
internal sealed class LinuxInstallFiles
{
    internal const string Manifest = "AgoraDesktop.files";
    private static readonly string[] Programs = ["AgoraDesktop", "agora-preview", "agora-controls", "agora-screencast"];
    private readonly string root;
    private readonly Dictionary<string, string> hashes = new(StringComparer.Ordinal);
    internal string Identity { get; }

    internal LinuxInstallFiles(string directory)
    {
        root = directory;
        var manifest = Path.Combine(root, Manifest);
        CheckRegularPath(root);
        CheckRegularPath(manifest);
        if (!File.Exists(manifest) || new FileInfo(manifest).Length is 0 or > 4_194_304)
            throw new InvalidDataException("No valid Agora Desktop installation was found at the selected location.");
        Identity = Hash(manifest);
        foreach (string line in File.ReadLines(manifest))
        {
            if (line.Length <= 66 || line[64..66] != "  " || !line[..64].All(char.IsAsciiHexDigit) ||
                line[66..] == Manifest || line[66..].Any(char.IsControl) ||
                line[66..].Split('/').Any(part => part is "" or "." or "..") ||
                !hashes.TryAdd(line[66..], line[..64].ToUpperInvariant()))
                throw new InvalidDataException("Invalid Agora Desktop file list.");
        }
        foreach (string name in Programs.Append("agora.png").Append("AgoraDesktop.dll").Append("Notices/Dependencies.txt"))
            if (!hashes.ContainsKey(name)) throw new InvalidDataException($"The package is missing {name}.");
        Verify();
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private void Verify()
    {
        // Reject extra directories too. An empty mount or folder might belong to the user.
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in hashes.Keys)
            for (var parent = Path.GetDirectoryName(file); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                directories.Add(parent);
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        while (pending.TryPop(out var current))
        {
            foreach (var item in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                CheckRegularPath(item.FullName);
                var relative = Path.GetRelativePath(root, item.FullName);
                if (item is DirectoryInfo && directories.Contains(relative))
                {
                    pending.Push(item.FullName);
                    continue;
                }
                if (relative == Manifest) continue;
                if (!hashes.TryGetValue(relative, out var hash) || item is not FileInfo ||
                    !string.Equals(Hash(item.FullName), hash, StringComparison.Ordinal))
                    throw new InvalidDataException($"Unexpected or changed file in the installation: {relative}");
                count++;
            }
        }
        if (count != hashes.Count || Hash(Path.Combine(root, Manifest)) != Identity)
            throw new InvalidDataException("The installation is incomplete or changed during verification.");
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string source, string target);

    internal void CopyTo(string empty, bool linkIfPossible = false)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        foreach (string name in hashes.Keys.Append(Manifest))
        {
            string target = Path.Combine(empty, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var source = Path.Combine(root, name);
            // A running uninstaller only reads its copy. Never chmod a link to
            // the original install. Filesystems without hardlinks use a copy.
            if (linkIfPossible && Link(source, target) == 0) continue;
            File.Copy(source, target, overwrite: false);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            // Old installs lack the optional helper but must remain upgradeable.
            if (name == "agora-tailcat" || Programs.Contains(name)) mode |= UnixFileMode.UserExecute;
            File.SetUnixFileMode(target, mode);
        }
        if (new LinuxInstallFiles(empty).Identity != Identity)
            throw new InvalidDataException("The staged package failed verification.");
    }

    internal void RemoveFrom(string directory)
    {
        var paths = hashes.Keys.Append(Manifest).Select(x => Path.Combine(directory, x)).ToArray();
        foreach (string path in paths) File.Delete(path);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in paths)
            for (var folder = Path.GetDirectoryName(file); folder != null && folder != directory; folder = Path.GetDirectoryName(folder))
                folders.Add(folder);
        foreach (string folder in folders.OrderByDescending(f => f.Length)) Directory.Delete(folder);
        Directory.Delete(directory);
    }
}
