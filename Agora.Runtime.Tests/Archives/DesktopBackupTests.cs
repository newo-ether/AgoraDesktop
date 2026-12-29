using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopBackupTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 10, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task DefaultOffCreatesNoWorkerTimerDestinationOrBackupAndManualExportStillWorks()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        Assert.Equal(new DesktopBackupOptions(Enabled: false, Directory: null, PeriodHours: 24), runtime.ReadBackupOptions());
        Assert.Same(Task.CompletedTask, runtime.Backups.ScheduledWork);
        Assert.Equal("disabled", (await runtime.CheckBackupAsync(Token)).State);
        Assert.Equal(0, clock.TimerCount);
        Assert.Empty(Directory.EnumerateFiles(paths.Root, "*.agora", SearchOption.AllDirectories));
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("lastDesktopBackupTimestamp", out _));
        string file = Path.Combine(paths.Root, "manual.agora");
        await runtime.ExportArchiveAsync(file, new(false, false, false, true), Token);
        Assert.True(File.Exists(file));
        Assert.False(runtime.ReadBackupOptions().Enabled);
    }

    [Fact]
    public async Task InvalidOptInNeverWritesPreferencesOrCreatesADestination()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string before = runtime.Settings.Read().Json;
        Assert.Throws<ArgumentException>(() => runtime.ConfigureBackup(new(true)));
        Assert.Throws<ArgumentException>(() => runtime.ConfigureBackup(new(true, "relative")));
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ConfigureBackup(new(PeriodHours: 0)));
        Assert.Throws<ArgumentException>(() => runtime.ConfigureBackup(new(Categories: new(false, false, false, false))));
        Assert.Equal(before, runtime.Settings.Read().Json);
    }

    [Fact]
    public async Task DueBackupIsSerializedUsesLatestBaselineAndOnlyAdvancesClockAfterSuccess()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        string folder = Path.Combine(paths.Root, "chosen");
        runtime.Settings.Update(root => root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds());
        runtime.ConfigureBackup(new(true, folder, Categories: new(true, false, false, false)));
        await clock.TimerCreated.Task.WaitAsync(Token);
        Assert.False(Directory.Exists(folder));
        Assert.Equal("not_due", (await runtime.CheckBackupAsync(Token)).State);
        clock.Now = Start.AddDays(1);
        var first = await runtime.CheckBackupAsync(Token);
        Assert.Equal("success", first.State);
        Assert.Equal(0, first.Archive!.ReusedConversations);
        byte[] original = File.ReadAllBytes(first.Path!);
        Assert.Equal(clock.Now.ToUnixTimeMilliseconds(), Last(runtime));
        clock.Now = Start.AddDays(2);
        var results = await Task.WhenAll(runtime.CheckBackupAsync(Token), runtime.CheckBackupAsync(Token));
        var next = Assert.Single(results, value => value.State == "success");
        Assert.Equal("not_due", Assert.Single(results, value => value.State != "success").State);
        Assert.Equal(1, next.Archive!.ReusedConversations);
        Assert.Equal(original, File.ReadAllBytes(first.Path!));
        Assert.Equal(2, Directory.GetFiles(folder, "Agora_backup_*.agora").Length);
        using var archive = new NativeArchive(next.Path!, Token);
        Assert.Equal(2, archive.GraphRecords(Token).Count(row => row.Array == "messages"));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp*"));
    }

    [Fact]
    public async Task FailureAndCancellationKeepPreviousTimestampAndDisabledConfigurationSurvivesRestart()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock();
        string blocked = Path.Combine(paths.Root, "blocked");
        await using (var runtime = new DesktopRuntime(paths, clock: clock))
        {
            File.WriteAllText(blocked, "keep");
            runtime.Settings.Update(root => root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds());
            runtime.ConfigureBackup(new(true, blocked));
            await clock.TimerCreated.Task.WaitAsync(Token);
            clock.Now = Start.AddDays(1);
            var failure = await runtime.CheckBackupAsync(Token);
            Assert.Equal("failed", failure.State);
            Assert.Contains("IOException", failure.Error);
            Assert.Equal(Start.ToUnixTimeMilliseconds(), Last(runtime));
            Assert.Equal("keep", File.ReadAllText(blocked));
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.CheckBackupAsync(stop.Token));
            Assert.Equal(Start.ToUnixTimeMilliseconds(), Last(runtime));
            runtime.ConfigureBackup(new(false, blocked));
            Assert.Equal("disabled", (await runtime.CheckBackupAsync(Token)).State);
        }
        var restartedClock = new Clock();
        await using var restarted = new DesktopRuntime(paths, clock: restartedClock);
        Assert.Equal(new DesktopBackupOptions(false, blocked), restarted.ReadBackupOptions());
        Assert.Equal(0, restartedClock.TimerCount);
        Assert.Equal("disabled", (await restarted.CheckBackupAsync(Token)).State);
    }

    [Fact]
    public async Task ExitCancelsScheduledDelayAndRejectsFurtherBackupWork()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock();
        var runtime = new DesktopRuntime(paths, clock: clock);
        runtime.Settings.Update(root => root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds());
        runtime.ConfigureBackup(new(true, Path.Combine(paths.Root, "chosen")));
        await clock.TimerCreated.Task.WaitAsync(Token);
        Assert.Equal(1, clock.TimerCount);
        await runtime.DisposeAsync();
        Assert.Equal(0, clock.ActiveTimers);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.CheckBackupAsync(Token));
        Assert.Throws<ObjectDisposedException>(() => runtime.ConfigureBackup(new()));
        Assert.False(Directory.Exists(Path.Combine(paths.Root, "chosen")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedBackupPreferencesCannotEnableSchedulingOrChangeLocalDirectory(bool replace)
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "import.agora");
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database))
            NativeConversationArchive.Export(seed, file, Path.Combine(paths.Root, "work"), Token,
                portableEntries: new Dictionary<string, string> { ["settings.json"] = """
                    {"backupEnabled":true,"desktopBackup":{"Enabled":true,"Directory":"C:/never-use","PeriodHours":1},
                     "lastDesktopBackupTimestamp":999999,"autoBackupEnabled":true,"autoBackupDirectory":"C:/never-use"}
                    """ });
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: clock);
        string chosen = Path.Combine(runtime.Paths.Root, "chosen");
        runtime.ConfigureBackup(new(false, chosen, 72));
        using var archive = new NativeArchive(file, Token);
        var result = await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip,
            Settings: replace ? NativeImportStrategy.Replace : NativeImportStrategy.Merge), Token);
        Assert.Equal(new DesktopBackupOptions(false, chosen, 72), runtime.ReadBackupOptions());
        Assert.Equal(0, clock.TimerCount);
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("lastDesktopBackupTimestamp", out _));
        Assert.Contains(result.Warnings, warning => warning.Contains("desktopBackup", StringComparison.Ordinal));
        string exported = Path.Combine(paths.Root, "export.agora");
        await runtime.ExportArchiveAsync(exported, new(false, false, false, true), Token);
        using var output = new NativeArchive(exported, Token);
        Assert.DoesNotContain("Backup", output.ReadJson("settings.json").GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RetentionKeepsOnlyNewestOwnedBackupsAndSurvivesRestart()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        var clock = new Clock();
        string folder = Path.Combine(paths.Root, "chosen");
        Directory.CreateDirectory(folder);
        var unrelated = Path.Combine(folder, "Agora_backup_2025-01-01_00-00-00-000_" + Guid.NewGuid().ToString("N") + ".agora");
        File.WriteAllText(unrelated, "manually copied file");
        string first, second;
        await using (var runtime = new DesktopRuntime(paths, clock: clock))
        {
            runtime.Settings.Update(root => root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds());
            runtime.ConfigureBackup(new(true, folder, Categories: new(true, false, false, false), DeleteOldBackups: true, MaxCount: 2));
            await clock.TimerCreated.Task.WaitAsync(Token);
            clock.Now = Start.AddDays(1);
            first = (await runtime.CheckBackupAsync(Token)).Path!;
            clock.Now = Start.AddDays(2);
            second = (await runtime.CheckBackupAsync(Token)).Path!;
            Assert.True(File.Exists(first));
        }

        var nextClock = new Clock { Now = Start.AddDays(2) };
        await using var reopened = new DesktopRuntime(paths, clock: nextClock);
        await nextClock.TimerCreated.Task.WaitAsync(Token);
        Assert.Equal(2, reopened.ReadBackupOptions().MaxCount);
        nextClock.Now = Start.AddDays(3);
        var simultaneous = await Task.WhenAll(reopened.CheckBackupAsync(Token), reopened.CheckBackupAsync(Token));
        var third = Assert.Single(simultaneous, result => result.State == "success").Path!;
        Assert.Equal("not_due", Assert.Single(simultaneous, result => result.State != "success").State);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(third));
        Assert.Equal("manually copied file", File.ReadAllText(unrelated));
        File.AppendAllText(second, "edited");
        var configured = reopened.ReadBackupOptions();
        reopened.ConfigureBackup(configured with { Enabled = false, MaxCount = 1 });
        var ready = nextClock.NextTimer();
        reopened.ConfigureBackup(configured with { MaxCount = 1 });
        await ready.WaitAsync(Token);
        Assert.True(File.Exists(third));
        nextClock.Now = Start.AddDays(4);
        await reopened.CheckBackupAsync(Token);
        Assert.True(File.Exists(second));
        Assert.False(File.Exists(third));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task PartialExportsCannotPruneOrBecomeAnIncrementalSourceOnTheNextAttempt()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        var directory = Path.Combine(paths.Root, "chosen");
        runtime.Settings.Update(root =>
        {
            root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds();
            root["desktopBackupHistory"] = "broken";
        });
        runtime.ConfigureBackup(new(true, directory, Categories: new(true, false, false, false),
            DeleteOldBackups: true, MaxCount: 1));
        await clock.TimerCreated.Task.WaitAsync(Token);
        clock.Now = Start.AddDays(1);
        var first = await runtime.CheckBackupAsync(Token);
        Assert.True(first.Archive!.CompleteExport);
        using (var raw = SqliteStorageSchemaTests.Open(paths.Database))
            SqliteStorageSchemaTests.Sql(raw, """
                UPDATE messages SET payload=json_set(payload,'$.images',json_array('missing.png')) WHERE id='u';
                UPDATE conversations SET data_changed_at=data_changed_at+1;
                """);
        for (int day = 2; day <= 3; day++)
        {
            clock.Now = Start.AddDays(day);
            var partial = await runtime.CheckBackupAsync(Token);
            Assert.Equal("success", partial.State);
            Assert.False(partial.Archive!.CompleteExport);
            Assert.NotEmpty(partial.Archive.Warnings);
            Assert.True(File.Exists(first.Path));
            Assert.Equal(first.Path, BackupRetention.LatestComplete(runtime.Settings.Read().Element, directory));
        }
    }

    [Fact]
    public async Task ReconfigurationWhileAnExplicitExportIsBlockedCannotPruneOrAdvanceTheNewSchedule()
    {
        var paths = DesktopRuntimeTests.Paths();
        var folder = Directory.CreateDirectory(Path.Combine(paths.Root, "chosen")).FullName;
        var store = new DesktopSettingsStore(paths);
        var clock = new Clock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<NativeArchiveResult> Export(string file, NativeExportSelection selection, string? prior, CancellationToken token)
        {
            File.WriteAllText(file, "new");
            started.SetResult();
            await resume.Task.WaitAsync(token);
            return new(1, []) { CompleteExport = true };
        }
        var scheduler = new DesktopBackupScheduler(store, Export, clock);
        var old = Path.Combine(folder, "Agora_backup_test_" + Guid.NewGuid().ToString("N") + ".agora");
        File.WriteAllText(old, "old");
        store.Update(root =>
        {
            root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds();
            BackupRetention.Prepare(JsonSerializer.SerializeToElement(root), old, 1).Record(root);
        });
        try
        {
            var options = new DesktopBackupOptions(true, folder, DeleteOldBackups: true, MaxCount: 1);
            scheduler.ConfigureBackup(options);
            await clock.TimerCreated.Task.WaitAsync(Token);
            clock.Now = Start.AddDays(1);
            var pending = scheduler.CheckBackupAsync(Token);
            await started.Task.WaitAsync(Token);
            scheduler.ConfigureBackup(options with { Enabled = false });
            var disabled = store.Read().Json;
            resume.SetResult();
            Assert.Equal("success", (await pending).State);
            Assert.Equal(disabled, store.Read().Json);
            Assert.True(File.Exists(old));
            Assert.Equal("disabled", (await scheduler.CheckBackupAsync(Token)).State);
        }
        finally
        {
            resume.TrySetResult();
            await scheduler.StopAsync();
        }
    }

    [Fact]
    public async Task StaleBackupEditorCannotRestoreRevokedCleanupOrRestartTheSchedule()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        runtime.Settings.Update(root => root["lastDesktopBackupTimestamp"] = Start.ToUnixTimeMilliseconds());
        var options = new DesktopBackupOptions(true, Path.Combine(paths.Root, "chosen"), DeleteOldBackups: true);
        runtime.ConfigureBackup(options);
        await clock.TimerCreated.Task.WaitAsync(Token);
        var editor = runtime.BackupSettings;
        var displayed = editor.ReadBackupOptions();
        runtime.ConfigureBackup(options with { Enabled = false, DeleteOldBackups = false });
        var retired = runtime.Backups.ScheduledWork;
        var disabled = runtime.Settings.Read().Json;
        Assert.False(editor.TryConfigureBackup(displayed, displayed with { MaxCount = 1 }));
        Assert.Same(retired, runtime.Backups.ScheduledWork);
        await retired.WaitAsync(Token);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Equal(disabled, runtime.Settings.Read().Json);
        Assert.False(Directory.Exists(options.Directory));
    }

    [Fact]
    public async Task CompetingEditorsPublishOnceAndPreserveNewerExtensionsAndOtherPreferences()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var initial = new DesktopBackupOptions(Categories: new(true, true, true, true));
        runtime.ConfigureBackup(initial);
        var editor = runtime.BackupSettings;
        var displayed = editor.ReadBackupOptions();
        runtime.Settings.Update(root =>
        {
            root["desktopBackup"]!["future"] = new JsonObject { ["input"] = "عربي" };
            root["desktopBackup"]!["Categories"]!["extra"] = 17;
            root["unrelated"] = true;
        });
        var changes = new[] { displayed with { Categories = new(true, true, false, false) }, displayed with { MaxCount = 19 } };
        var results = await Task.WhenAll(changes.Select(next => Task.Run(() => editor.TryConfigureBackup(displayed, next), Token)));
        Assert.Single(results, changed => changed);
        Assert.Equal(changes[Array.IndexOf(results, true)], runtime.ReadBackupOptions());
        var settings = runtime.Settings.Read().Element;
        Assert.True(settings.GetProperty("unrelated").GetBoolean());
        Assert.Equal("عربي", settings.GetProperty("desktopBackup").GetProperty("future").GetProperty("input").GetString());
        Assert.Equal(17, settings.GetProperty("desktopBackup").GetProperty("Categories").GetProperty("extra").GetInt32());
    }

    [Fact]
    public async Task CancellationCanReenterConfigurationWhileRetirementDrainsThePreviousExport()
    {
        var paths = DesktopRuntimeTests.Paths();
        var store = new DesktopSettingsStore(paths);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disabled = new DesktopBackupOptions(false, Path.Combine(paths.Root, "chosen"));
        var newer = disabled with { MaxCount = 4 };
        DesktopBackupScheduler scheduler = null!;
        async Task<NativeArchiveResult> Export(string file, NativeExportSelection selection, string? baseline, CancellationToken token)
        {
            using var callback = token.Register(() =>
            {
                try { changed.TrySetResult(scheduler.TryConfigureBackup(disabled, newer)); }
                catch (Exception failure) { changed.TrySetException(failure); }
            });
            started.TrySetResult();
            await release.Task;
            throw new OperationCanceledException(token);
        }
        scheduler = new DesktopBackupScheduler(store, Export, new Clock());
        try
        {
            scheduler.ConfigureBackup(disabled with { Enabled = true });
            await started.Task.WaitAsync(Token);
            scheduler.ConfigureBackup(disabled);
            Assert.True(await changed.Task.WaitAsync(Token));
            Assert.False(scheduler.ScheduledWork.IsCompleted);
            release.TrySetResult();
            await scheduler.ScheduledWork.WaitAsync(Token);
            Assert.Equal(newer, scheduler.ReadBackupOptions());
        }
        finally
        {
            release.TrySetResult();
            await scheduler.StopAsync();
        }
    }

    [Fact]
    public async Task LegacySettingsStayOptedOutAndChangingCountDoesNotChangeScheduleOrRunCleanup()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths, clock: new Clock());
        runtime.Settings.Update(root => root["desktopBackup"] = JsonNode.Parse("""{"Enabled":false,"PeriodHours":72}"""));
        var before = runtime.ReadBackupOptions();
        Assert.False(before.DeleteOldBackups);
        Assert.Equal(3, before.MaxCount);
        foreach (var value in new[] { 1, 2, 5, 23, 365, int.MaxValue })
        {
            runtime.ConfigureBackup(before with { MaxCount = value });
            Assert.Equal(before with { MaxCount = value }, runtime.ReadBackupOptions());
        }
        foreach (var invalid in new[] { -1, 0 })
            Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ConfigureBackup(before with { MaxCount = invalid }));
        Assert.Equal(int.MaxValue, runtime.ReadBackupOptions().MaxCount);
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("lastDesktopBackupTimestamp", out _));
    }

    [Fact]
    public void MissingNewBackupPreventsCleanupAndHistoryCannotEscapeChosenDirectory()
    {
        string directory = Directory.CreateTempSubdirectory("agora-backup-test-").FullName;
        string NewPath() => Path.Combine(directory, "Agora_backup_2026-01-01_00-00-00-000_" + Guid.NewGuid().ToString("N") + ".agora");
        string first = NewPath(), second = NewPath();
        try
        {
            File.WriteAllText(first, "old");
            File.WriteAllText(second, "new");
            var settings = new JsonObject();
            BackupRetention.Prepare(JsonSerializer.SerializeToElement(settings), first, 1).Record(settings);
            var files = settings["desktopBackupHistory"]!["Files"]!.AsArray();
            var fake = files[0]!.DeepClone();
            fake["Name"] = "Agora_backup_../" + Path.GetFileName(first);
            files.Add(fake);
            var retention = BackupRetention.Prepare(JsonSerializer.SerializeToElement(settings), second, 1);
            var excess = Assert.Single(retention.Excess);
            File.Delete(second);
            Assert.Throws<IOException>(() => retention.DeleteIfUnchanged(excess));
            Assert.Equal("old", File.ReadAllText(first));
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
            Directory.Delete(directory);
        }
    }

    private static long Last(DesktopRuntime runtime) => runtime.Settings.Read().Element.GetProperty("lastDesktopBackupTimestamp").GetInt64();

    private sealed class Clock : TimeProvider
    {
        private long ticks = Start.UtcTicks;
        private int created, active;
        public DateTimeOffset Now { get => new(Interlocked.Read(ref ticks), TimeSpan.Zero); set => Interlocked.Exchange(ref ticks, value.UtcTicks); }
        public int TimerCount => Volatile.Read(ref created);
        public int ActiveTimers => Volatile.Read(ref active);
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? next;
        public Task NextTimer() => (next = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TimerOwner(base.CreateTimer(callback, state, dueTime, period), () => Interlocked.Decrement(ref active));
            Interlocked.Increment(ref created);
            Interlocked.Increment(ref active);
            TimerCreated.TrySetResult();
            Interlocked.Exchange(ref next, null)?.TrySetResult();
            return timer;
        }
    }

    private sealed class TimerOwner(ITimer timer, Action released) : ITimer
    {
        private int disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
        public void Dispose()
        {
            timer.Dispose();
            if (Interlocked.Exchange(ref disposed, 1) == 0) released();
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
