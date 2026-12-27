namespace Agora.Execution;

// Hardware is read only while saving a crash. Do not collect machine or device identifiers.
internal readonly record struct DesktopCrashHardware(string? CpuModel, int? LogicalCores, long? TotalRamBytes)
{
    internal static DesktopCrashHardware Read() => ExecutionPlatform.Current.CrashHardware();

    internal static string? Model(string? candidate) =>
        candidate?.Trim() is { Length: > 0 and <= 128 } name && !name.Any(char.IsControl) ? name : null;
}
