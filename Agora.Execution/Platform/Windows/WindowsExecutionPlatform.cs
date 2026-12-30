using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Diagnostics;
using System.Text;
using System.Security.Principal;

namespace Agora.Execution;

internal sealed class WindowsExecutionPlatform : ExecutionPlatform
{
    internal override FiloManagement.FiloDriver FiloDriver { get; } = OperatingSystem.IsWindows()
        ? new FiloManagement.WindowsFiloDriver() : throw new PlatformNotSupportedException();
    public override IProviderKeyVault CreateVault(string prefix = "AgoraDesktop.Provider.") => new WindowsProviderKeyVault(prefix);
    internal override IRecordProtection Protection(bool persisted) => new WindowsRecordProtection();
    internal override bool SupportsPeerTls => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    internal override string FiloUploadsPath
    {
        get
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidDataException();
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Filo", "agents", sid, "uploads");
        }
    }

    internal override IConchKeyPair NewKeyPair(byte[]? secret = null, byte[]? publicKey = null) =>
        new WindowsX25519(secret, publicKey);
    public override string ExamplePath => "C:/My Files/a b.png";
    public override string ShellName => "PowerShell";
    public override string LocalDevice => "Local Windows";
    public override string LocalShellHint => "Run PowerShell and access local files as the current Windows user";
    internal override void ConfigureShell(ProcessStartInfo start)
    {
        start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ProgressPreference='SilentlyContinue'; " +
                "& ([ScriptBlock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String([Console]::ReadLine()))))")) })
            start.ArgumentList.Add(arg);
    }
    internal override void WriteScript(StreamWriter writer, string command) =>
        writer.WriteLine(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
    internal override IProcessGroup ProcessGroup() => new WindowsProcessJob();

    internal override string Executable(string tool) => tool + ".exe";
    internal override bool IsLocalDiskPath(string path) => Path.IsPathFullyQualified(path)
        && !path.StartsWith(@"\\") && !path.StartsWith("//") && !path.AsSpan(2).Contains(':');
    internal override void CommitFile(string stage, string path, bool replace)
    {
        if (replace) File.Replace(stage, path, null);
        else File.Move(stage, path);
    }
    internal override void EnsurePrivateDirectory(string path) => Directory.CreateDirectory(path);
    internal override X509KeyStorageFlags CertificateKeyFlags => X509KeyStorageFlags.UserKeySet;

    internal override DesktopCrashHardware CrashHardware()
    {
        if (!OperatingSystem.IsWindows()) return default;
        string? model = null;
        int? cores = null;
        long? bytes = null;
        try
        {
            using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (processor?.GetValue("ProcessorNameString", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                    is string name) model = DesktopCrashHardware.Model(name);
        }
        catch (Exception) { }
        try
        {
            // Include all processor groups, independent of process affinity and job limits.
            uint count = GetActiveProcessorCount(0xffff);
            if (count is > 0 and <= int.MaxValue) cores = (int)count;
        }
        catch (Exception) { }
        try
        {
            if (GetPhysicallyInstalledSystemMemory(out ulong kib) && kib is > 0 and <= long.MaxValue / 1024)
                bytes = (long)kib * 1024;
        }
        catch (Exception) { }
        return new(model, cores, bytes);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);
}
