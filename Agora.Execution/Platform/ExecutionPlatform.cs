using System.Diagnostics;

namespace Agora.Execution;

public interface IConchKeyPair : IDisposable
{
    byte[] PublicKey { get; }
    byte[] Derive(byte[] publicKey);
}

internal interface IProcessGroup : IDisposable
{
    void Attach(Process process);
    void Stop();
}

// Native services selected once, at the edge of the execution layer. Protocol
// types, model clients and the conversation store have no OS dependencies.
public abstract partial class ExecutionPlatform
{
    private protected ExecutionPlatform() { }
    public static ExecutionPlatform Current { get; } = Create();

    private static ExecutionPlatform Create()
    {
#if !AGORA_LINUX_PACKAGE
        if (OperatingSystem.IsWindows()) return new WindowsExecutionPlatform();
#endif
#if !AGORA_WINDOWS_PACKAGE
        if (OperatingSystem.IsLinux()) return new LinuxExecutionPlatform();
#endif
        throw new PlatformNotSupportedException();
    }

    public abstract IProviderKeyVault CreateVault(string prefix = "AgoraDesktop.Provider.");
    internal abstract IRecordProtection Protection(bool persisted);
    internal abstract bool SupportsPeerTls { get; }
    internal abstract FiloManagement.FiloDriver FiloDriver { get; }
    internal abstract string FiloUploadsPath { get; }
    internal virtual string FiloEndpoint(string name) => name;
    internal virtual FileStream OpenFiloKey(string path) => File.OpenRead(path);
    internal abstract IConchKeyPair NewKeyPair(byte[]? secret = null, byte[]? publicKey = null);
    public StringComparison PathComparison => Path.DirectorySeparatorChar == '\\'
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public abstract string ExamplePath { get; }
    public abstract string ShellName { get; }
    public abstract string LocalDevice { get; }
    public abstract string LocalShellHint { get; }
    internal abstract void ConfigureShell(ProcessStartInfo start);
    internal abstract void WriteScript(StreamWriter writer, string command);
    internal abstract IProcessGroup ProcessGroup();
    internal abstract DesktopCrashHardware CrashHardware();
    internal abstract void EnsurePrivateDirectory(string path);
    internal abstract System.Security.Cryptography.X509Certificates.X509KeyStorageFlags CertificateKeyFlags { get; }
    internal abstract bool IsLocalDiskPath(string path);
    internal virtual Stream CreateStage(string stage) => File.Open(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    internal abstract void CommitFile(string stage, string path, bool replace);
    internal abstract string Executable(string tool);
}
