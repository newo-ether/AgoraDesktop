using System.Diagnostics;
using System.Text;
using System.Security.Principal;

namespace Agora.Execution;

internal sealed partial class WindowsExecutionPlatform : ExecutionPlatform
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
}
