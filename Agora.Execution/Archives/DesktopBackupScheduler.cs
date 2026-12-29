using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

// Scheduled and explicit checks share one gate. No lock is held while exporting or draining.
internal sealed class DesktopBackupScheduler
{
    internal delegate Task<NativeArchiveResult> Export(
        string destination, NativeExportSelection selection, string? baseline, CancellationToken token);

    private readonly DesktopSettingsStore settingsStore;
    private readonly Export export;
    internal Task ScheduledWork { get { lock (backupScheduleGate) return backupPump; } }

    private readonly SemaphoreSlim backupGate = new(1, 1);
    private readonly object backupScheduleGate = new();
    private readonly CancellationTokenSource backupStop = new();
    private CancellationTokenSource? backupScheduleStop;
    private Task backupPump = Task.CompletedTask;
    private long backupRevision;
    private readonly TimeProvider backupClock;
    public DesktopBackupResult? LastBackupResult { get; private set; }

    public DesktopBackupOptions ReadBackupOptions()
    {
        var settings = settingsStore.Read().Element;
        if (!settings.TryGetProperty("desktopBackup", out var value)) return new();
        var result = JsonSerializer.Deserialize<DesktopBackupOptions>(value)
            ?? throw new InvalidDataException("Invalid desktop backup settings.");
        ValidateBackup(result);
        return result;
    }

    public void ConfigureBackup(DesktopBackupOptions options)
    {
        ValidateBackup(options);
        lock (backupScheduleGate)
        {
            ObjectDisposedException.ThrowIf(backupStop.IsCancellationRequested, this);
            settingsStore.Update(root => root["desktopBackup"] = JsonSerializer.SerializeToNode(options));
            backupRevision++;
            ScheduleBackup(options.Enabled);
        }
    }

    private static void ValidateBackup(DesktopBackupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Backup count must be positive.");
        if (options.PeriodHours is < 1 or > 8760)
            throw new ArgumentOutOfRangeException(nameof(options), "Backup period must be between 1 and 8760 hours.");
        if (options.Directory is not null && !Path.IsPathFullyQualified(options.Directory))
            throw new ArgumentException("Backup directory must be absolute.", nameof(options));
        if (options.Enabled && string.IsNullOrWhiteSpace(options.Directory))
            throw new ArgumentException("Select a backup directory before enabling backup.", nameof(options));
        var categories = options.Categories ?? new(true, true, true, true);
        if (!categories.Conversations && !categories.Memories && !categories.SystemPrompts && !categories.Settings)
            throw new ArgumentException("Select at least one backup category.", nameof(options));
    }

    internal DesktopBackupScheduler(DesktopSettingsStore settings, Export export, TimeProvider? clock)
    {
        settingsStore = settings;
        this.export = export;
        backupClock = clock ?? TimeProvider.System;
        lock (backupScheduleGate) ScheduleBackup(ReadBackupOptions().Enabled);
    }

    // Disabled startup creates no worker or timer. Reconfiguration drains the previous owner first.
    private void ScheduleBackup(bool enabled)
    {
        var schedule = backupScheduleStop;
        backupScheduleStop = null;
        if (schedule is not null)
        {
            schedule.Cancel();
            var retiring = backupPump;
            _ = retiring.ContinueWith(_ => schedule.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (!enabled) return;
        var previous = backupPump;
        var source = CancellationTokenSource.CreateLinkedTokenSource(backupStop.Token);
        backupScheduleStop = source;
        backupPump = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                while (!source.IsCancellationRequested)
                {
                    await CheckBackupAsync(source.Token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromMinutes(1), backupClock, source.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        });
    }

    public async Task<DesktopBackupResult> CheckBackupAsync(CancellationToken token = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, backupStop.Token);
        await backupGate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            DesktopBackupOptions options;
            long revision;
            lock (backupScheduleGate)
            {
                options = ReadBackupOptions();
                revision = backupRevision;
            }
            if (!options.Enabled) return new("disabled");
            var settings = settingsStore.Read().Element;
            long now = backupClock.GetUtcNow().ToUnixTimeMilliseconds();
            long last = settings.TryGetProperty("lastDesktopBackupTimestamp", out var value) ? value.GetInt64() : 0;
            if (now - last < TimeSpan.FromHours(options.PeriodHours).TotalMilliseconds) return new("not_due");
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Directory!));
            foreach (var info in BackupAncestors(directory))
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Backup destination cannot use a link.");
            Directory.CreateDirectory(directory);
            string destination = Path.Combine(directory, "Agora_backup_" + backupClock.GetUtcNow().ToString("yyyy-MM-dd_HH-mm-ss-fff")
                + "_" + Guid.NewGuid().ToString("N") + ".agora");
            string? baseline = options.DeleteOldBackups
                ? BackupRetention.LatestComplete(settings, directory)
                : Directory.EnumerateFiles(directory, "Agora_backup_*.agora", SearchOption.TopDirectoryOnly)
                .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            var result = await export(destination, options.Categories ?? new(true, true, true, true), baseline, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            var retention = options.DeleteOldBackups && result.CompleteExport
                ? BackupRetention.Prepare(settings, destination, options.MaxCount)
                : null;
            lock (backupScheduleGate)
            {
                stop.Token.ThrowIfCancellationRequested();
                // A direct check may outlive reconfiguration even when the timer has retired.
                if (revision != backupRevision) return new("success", destination, result);
                settingsStore.Update(root =>
                {
                    root["lastDesktopBackupTimestamp"] = now;
                    retention?.Record(root);
                });
            }

            if (retention != null)
            {
                foreach (var candidate in retention.Excess)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    try
                    {
                        lock (backupScheduleGate)
                        {
                            if (revision != backupRevision) break;
                            stop.Token.ThrowIfCancellationRequested();
                            retention.DeleteIfUnchanged(candidate);
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        result = result with { Warnings = [.. result.Warnings, "Backup cleanup: " + error.GetType().Name] };
                    }
                }
            }
            return LastBackupResult = new("success", destination, result);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            return LastBackupResult = new("failed", Error: error.GetType().Name + ": " + error.Message);
        }
        finally { backupGate.Release(); }
    }

    private static IEnumerable<DirectoryInfo> BackupAncestors(string directory)
    {
        for (DirectoryInfo? info = new(directory); info is not null; info = info.Parent)
            if (info.Exists) yield return info;
    }

    internal async Task StopAsync()
    {
        Task pending;
        lock (backupScheduleGate)
        {
            backupStop.Cancel();
            backupScheduleStop?.Cancel();
            pending = backupPump;
        }
        await pending.ConfigureAwait(false);
        await backupGate.WaitAsync().ConfigureAwait(false);
        backupGate.Release();
    }
}
