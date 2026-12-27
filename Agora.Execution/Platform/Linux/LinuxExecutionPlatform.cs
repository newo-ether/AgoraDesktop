using System.Diagnostics;
using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Agora.Execution;

internal sealed partial class LinuxExecutionPlatform : ExecutionPlatform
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
}
