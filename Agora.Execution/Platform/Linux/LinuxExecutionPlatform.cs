using static Agora.Execution.LinuxFileSystem;
using System.Text;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;
using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Agora.Execution;

internal sealed class LinuxExecutionPlatform : ExecutionPlatform
{
    private readonly IRecordProtection local = new LinuxRecordProtection(new LinuxKeyring("AgoraDesktop.Record."));
    private readonly IRecordProtection transient = new LinuxRecordProtection(new MemoryProviderKeyVault());
    internal override FiloManagement.FiloDriver FiloDriver { get; } = OperatingSystem.IsLinux()
        ? new FiloManagement.LinuxFiloDriver() : throw new PlatformNotSupportedException();
    public override IProviderKeyVault CreateVault(string prefix = "AgoraDesktop.Provider.") => new LinuxKeyring(prefix);
    internal override IRecordProtection Protection(bool persisted) => persisted ? local : transient;
    internal override bool SupportsPeerTls => true;

    internal override IConchKeyPair NewKeyPair(byte[]? secret = null, byte[]? publicKey = null) =>
        new PortableConchKey(secret, publicKey);
    public override string ExamplePath => "home/user/My Files/a b.png";
    public override string ShellName => "Bash";
    public override string LocalDevice => "Local Linux";
    public override string LocalShellHint => "Run Bash and access local files as the current Linux user";

    internal override void ConfigureShell(ProcessStartInfo start)
    {
        start.FileName = "/usr/bin/setsid";
        foreach (var arg in new[] { "/bin/bash", "--noprofile", "--norc", "-c",
            "IFS= read -r -d '' script || exit 125; exec </dev/null; eval \"$script\"" })
            start.ArgumentList.Add(arg);
        start.Environment.Remove("BASH_ENV");
        start.Environment.Remove("ENV");
    }

    internal override void WriteScript(StreamWriter writer, string command)
    {
        if (command.Contains('\0')) throw new ArgumentException("Shell command contains NUL.");
        // Keep user commands out of process arguments. The shell reads the
        // entire script before starting it, including embedded line breaks.
        writer.Write(command);
        writer.Write('\0');
    }

    internal override IProcessGroup ProcessGroup() => new LinuxProcessGroup();

    private sealed class PortableConchKey : IConchKeyPair
    {
        private byte[]? scalar;
        public byte[] PublicKey { get; } = new byte[32];
        internal PortableConchKey(byte[]? secret, byte[]? pub)
        {
            if (secret is not null && (secret.Length != 32 || pub?.Length != 32)) throw new ArgumentException("Invalid key length.");
            scalar = secret?.ToArray() ?? RandomNumberGenerator.GetBytes(32);
            X25519.GeneratePublicKey(scalar, 0, PublicKey, 0);
            if (pub != null && !CryptographicOperations.FixedTimeEquals(PublicKey, pub))
            {
                Dispose();
                throw new CryptographicException("Invalid X25519 key pair.");
            }
        }

        public byte[] Derive(byte[] publicKey)
        {
            ObjectDisposedException.ThrowIf(scalar is null, this);
            if (publicKey.Length != 32) throw new ArgumentException("Invalid peer key length.");
            var shared = new byte[32];
            if (!X25519.CalculateAgreement(scalar, 0, publicKey, 0, shared, 0))
                throw new CryptographicException("Invalid X25519 shared secret.");
            return shared;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref scalar, null) is { } secret) CryptographicOperations.ZeroMemory(secret);
        }
    }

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
