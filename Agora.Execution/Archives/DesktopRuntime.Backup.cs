using Agora.Storage;

namespace Agora.Execution;

public sealed record DesktopBackupOptions(bool Enabled = false, string? Directory = null, int PeriodHours = 24,
    NativeExportSelection? Categories = null, bool DeleteOldBackups = false, int MaxCount = 3);
public sealed record DesktopBackupResult(string State, string? Path = null, Agora.Storage.NativeArchiveResult? Archive = null, string? Error = null);

public sealed partial class DesktopRuntime
{
    internal DesktopBackupScheduler Backups { get; }
    public DesktopBackupResult? LastBackupResult => Backups.LastBackupResult;
    public DesktopBackupOptions ReadBackupOptions() => Backups.ReadBackupOptions();
    public void ConfigureBackup(DesktopBackupOptions options) => Backups.ConfigureBackup(options);
    public Task<DesktopBackupResult> CheckBackupAsync(CancellationToken token = default) => Backups.CheckBackupAsync(token);
}
