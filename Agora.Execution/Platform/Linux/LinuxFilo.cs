using static Agora.Execution.LinuxFileSystem;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution;

internal sealed partial class LinuxExecutionPlatform
{
    internal override string FiloUploadsPath => Path.Combine(
        Agora.Storage.DesktopDataPaths.UserDataDirectory, "Filo", "uploads");

    internal static string RuntimeDirectory()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var uid = UserId();
        var parent = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(parent) || !Path.IsPathFullyQualified(parent) ||
            Encoding.UTF8.GetByteCount(parent) > 54 ||
            Status(-100, parent, 0x100, 0x7ff, out var root) != 0 || root.Uid != uid || (root.Mode & 0xf03f) != 0x4000)
            parent = $"/run/user/{uid}";
        string dir = Directory.Exists(parent) ? Path.Combine(parent, "filo") : $"/tmp/filo-{uid}";
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Status(-100, dir, 0x100, 0x7ff, out var current) != 0 || current.Uid != uid || (current.Mode & 0xf03f) != 0x4000)
            throw new UnauthorizedAccessException("Filo requires a private runtime directory.");
        return dir;
    }

    internal override string FiloEndpoint(string name)
    {
        // AF_UNIX has a 108 byte address limit even when $HOME is very long.
        var file = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..40] + ".sock";
        return Path.Combine(RuntimeDirectory(), file);
    }

    internal override FileStream OpenFiloKey(string path)
    {
        static bool Private(Stat stat) =>
            (stat.Mode & 0xf03f) == 0x8000 && stat.Links == 1 && stat.Uid == UserId();
        if (Status(-100, path, 0x100, 0x7ff, out var before) != 0 || !Private(before))
            throw new UnauthorizedAccessException();
        var file = File.OpenRead(path);
        if (Status((int)file.SafeFileHandle.DangerousGetHandle(), "", 0x1000, 0x7ff, out var opened) == 0 && Private(opened))
            return file;
        file.Dispose();
        throw new UnauthorizedAccessException();
    }
}
