using System.Security.Cryptography.X509Certificates;

using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Agora.Execution;

internal sealed partial class WindowsExecutionPlatform
{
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
