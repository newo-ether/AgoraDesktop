using System.Globalization;
using System.Security.Cryptography.X509Certificates;

namespace Agora.Execution;

internal sealed partial class LinuxExecutionPlatform
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal override string Executable(string tool) => tool;
    internal override bool IsLocalDiskPath(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith("//");
    internal override Stream CreateStage(string stage)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        return new FileStream(stage, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }
    internal override void CommitFile(string stage, string path, bool replace)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        // Preserve execution and access bits on edits, never set privileged bits on replacement data.
        if (replace) File.SetUnixFileMode(stage, File.GetUnixFileMode(path) & (UnixFileMode)0x1ff);
        File.Move(stage, path, replace);
    }
    internal override void EnsurePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var directory = Directory.CreateDirectory(path, Owner);
        if (directory.LinkTarget != null) throw new IOException("Private folders cannot be symlinks.");
        File.SetUnixFileMode(path, Owner);
    }
    internal override X509KeyStorageFlags CertificateKeyFlags => X509KeyStorageFlags.EphemeralKeySet;

    internal override DesktopCrashHardware CrashHardware() =>
        ReadHardware("/proc/cpuinfo", "/proc/meminfo");

    internal static DesktopCrashHardware ReadHardware(string cpu, string mem)
    {
        string? model = null;
        int? cores = null;
        long? bytes = null;
        try
        {
            int count = 0;
            foreach (var line in File.ReadLines(cpu).Take(65536))
            {
                int separator = line.IndexOf(':');
                if (separator <= 0) continue;
                string name = line[..separator].Trim();
                if (name == "processor") count++;
                if (name is "model name" or "Processor") model ??= DesktopCrashHardware.Model(line[(separator + 1)..]);
            }
            if (count > 0) cores = count;
        }
        catch (Exception) { /* procfs may be masked. */ }
        try
        {
            foreach (var line in File.ReadLines(mem).Take(128))
            {
                if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
                var size = line[9..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (size is [var number, "kB"] && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long kib)
                    && kib is > 0 and <= long.MaxValue / 1024)
                    bytes = kib * 1024;
                break;
            }
        }
        catch (Exception) { }
        return new(model, cores, bytes);
    }
}
