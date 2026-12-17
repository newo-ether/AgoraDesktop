using System.Reflection;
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
        Assert.Same(Task.CompletedTask, typeof(DesktopRuntime).GetField("backupPump", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime));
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

    private static long Last(DesktopRuntime runtime) => runtime.Settings.Read().Element.GetProperty("lastDesktopBackupTimestamp").GetInt64();

    private sealed class Clock : TimeProvider
    {
        private long ticks = Start.UtcTicks;
        private int created, active;
        public DateTimeOffset Now { get => new(Interlocked.Read(ref ticks), TimeSpan.Zero); set => Interlocked.Exchange(ref ticks, value.UtcTicks); }
        public int TimerCount => Volatile.Read(ref created);
        public int ActiveTimers => Volatile.Read(ref active);
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TimerOwner(base.CreateTimer(callback, state, dueTime, period), () => Interlocked.Decrement(ref active));
            Interlocked.Increment(ref created);
            Interlocked.Increment(ref active);
            TimerCreated.TrySetResult();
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
