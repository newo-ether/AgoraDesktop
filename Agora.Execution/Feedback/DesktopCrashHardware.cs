using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Agora.Execution;

// Read only the three disclosed properties, at crash time. A failed hardware query
// must not prevent the remaining fields or the crash trace from being saved.
internal readonly record struct DesktopCrashHardware(string? CpuModel, int? LogicalCores, long? TotalRamBytes)
{
    internal static DesktopCrashHardware Read()
    {
        if (!OperatingSystem.IsWindows()) return default;
        string? model = null;
        int? cores = null;
        long? bytes = null;
        try
        {
            using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (processor?.GetValue("ProcessorNameString", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                    is string name && name.Trim() is { Length: > 0 and <= 128 } trimmed && !trimmed.Any(char.IsControl))
                model = trimmed;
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
