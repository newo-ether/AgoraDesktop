using Agora.Storage;

namespace Agora.Execution;

public sealed record DesktopBackupOptions(bool Enabled = false, string? Directory = null, int PeriodHours = 24,
    NativeExportSelection? Categories = null, bool DeleteOldBackups = false, int MaxCount = 3);
public sealed record DesktopBackupResult(string State, string? Path = null, Agora.Storage.NativeArchiveResult? Archive = null, string? Error = null);

public interface IBackupSettings
{
    DesktopBackupOptions ReadBackupOptions();
    bool TryConfigureBackup(DesktopBackupOptions expected, DesktopBackupOptions next);
}
