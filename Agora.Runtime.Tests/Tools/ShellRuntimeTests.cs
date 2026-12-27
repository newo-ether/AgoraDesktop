using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ShellRuntimeTests
{
    private static string Root() => Directory.CreateDirectory(Path.Combine(
        Path.GetDirectoryName(SqliteStorageSchemaTests.DatabasePath())!, "shell-" + Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task ConfirmationRejectsStaleAnswersAndTrustIsOnlyForThisControllerAndServer()
    {
        var controller = new ShellConfirmationController(() => true);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += () => { if (controller.Pending is not null) shown.TrySetResult(); };
        var first = controller.ConfirmAsync("c", "one", "test", TestContext.Current.CancellationToken);
        await shown.Task.WaitAsync(TestContext.Current.CancellationToken);
        var id = controller.Pending!.Id;
        var second = controller.ConfirmAsync("other", "one", "queued", TestContext.Current.CancellationToken);
        Assert.False(controller.Resolve(id + 1, true));
        Assert.False(first.IsCompleted);
        Assert.True(controller.Resolve(id, true, trustServer: true));
        Assert.False(controller.Resolve(id, false));
        Assert.True(await first);
        Assert.True(await second);
        Assert.Null(controller.Pending);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var third = controller.ConfirmAsync("c", "two", "not trusted", cancel.Token);
        Assert.NotNull(controller.Pending);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        Assert.Null(controller.Pending);
        var other = new ShellConfirmationController(() => true, TimeSpan.FromMilliseconds(10));
        Assert.False(await other.ConfirmAsync("c", "one", "not persisted", TestContext.Current.CancellationToken));
        Assert.Null(other.Pending);
    }

    [Fact]
    public async Task ConfirmationDisabledDoesNotCreatePromptAndCancelledCallerNeverBypassesIt()
    {
        var controller = new ShellConfirmationController(() => false);
        Assert.True(await controller.ConfirmAsync("c", "one", "test", TestContext.Current.CancellationToken));
        Assert.Null(controller.Pending);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.ConfirmAsync("c", "one", "test", cancelled.Token));
    }

    [Fact]
    public async Task ExpiredForegroundWaitKeepsOneJobAndLaterWaitReturnsTheSameOutput()
    {
        await using var jobs = new LocalShellJobs(Root());
        var first = await jobs.ExecuteAsync(OperatingSystem.IsLinux() ? "sleep .8; echo 'synthetic complete'" : "Start-Sleep -Milliseconds 800; Write-Output 'synthetic complete'", Root(),
            1, false, TestContext.Current.CancellationToken);
        Assert.Equal("running", first.State);
        var final = await jobs.WaitAsync(first.JobId, 20000, TestContext.Current.CancellationToken);
        Assert.Equal(first.JobId, final.JobId);
        Assert.Equal("succeeded", final.State);
        Assert.Equal(0, final.ExitCode);
        Assert.Contains("synthetic complete", final.Output);
        Assert.Single(jobs.List());
    }

    [Fact]
    public async Task RunCancellationStopsForegroundButNotExplicitBackgroundAndExitStopsBoth()
    {
        var root = Root();
        var jobs = new LocalShellJobs(root);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var foreground = await jobs.ExecuteAsync(OperatingSystem.IsLinux() ? "sleep 60" : "Start-Sleep -Seconds 60", root, 1, false, run.Token);
        var background = await jobs.ExecuteAsync(OperatingSystem.IsLinux() ? "sleep 60" : "Start-Sleep -Seconds 60", root, 1, true, run.Token);
        run.Cancel();
        var stopped = await jobs.WaitAsync(foreground.JobId, 20000, TestContext.Current.CancellationToken);
        Assert.Equal("stopped", stopped.State);
        Assert.Equal("running", jobs.Get(background.JobId).State);
        await jobs.DisposeAsync();
        Assert.Equal("stopped", jobs.Get(background.JobId).State);
        await using var reopened = new LocalShellJobs(root);
        Assert.Equal(2, reopened.List().Count);
        Assert.All(reopened.List(), job => Assert.Equal("stopped", job.State));
    }

    [Fact]
    public async Task OutputIsBoundedWhilePipesKeepDrainingAndNonzeroExitRemainsAResult()
    {
        await using var jobs = new LocalShellJobs(Root());
        var result = await jobs.ExecuteAsync(OperatingSystem.IsLinux() ? "head -c 1100000 /dev/zero | tr '\\\\0' x; echo stderr >&2; exit 7" : "[Console]::Write(('x' * 1100000)); [Console]::Error.Write('stderr'); exit 7", Root(),
            20000, false, TestContext.Current.CancellationToken);
        Assert.Equal("failed", result.State);
        Assert.Equal(7, result.ExitCode);
        Assert.True(result.Truncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Output) <= LocalShellJobs.MaximumOutputBytes);
    }

    [Fact]
    public async Task StopKillsChildProcessEvenWhenItHasIndependentLifetime()
    {
        var root = Root();
        await using var jobs = new LocalShellJobs(root);
        // Don't allocate a console for the grandchild. Windows Terminal can still
        // be attaching to a new console when StopAsync kills the process tree.
        string command = OperatingSystem.IsLinux() ? "sleep 60 & echo $!; wait" : """
            $start = New-Object System.Diagnostics.ProcessStartInfo
            $start.FileName = Join-Path $PSHOME 'powershell.exe'
            $start.Arguments = '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60'
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $child = [System.Diagnostics.Process]::Start($start)
            Write-Output $child.Id
            Start-Sleep -Seconds 60
            """;
        var child = await jobs.ExecuteAsync(command, root, 1, true, TestContext.Current.CancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        string output;
        do { await Task.Delay(20, deadline.Token); output = jobs.Get(child.JobId).Output.Trim(); } while (!int.TryParse(output, out _));
        var pid = int.Parse(output);
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        await jobs.StopAsync(child.JobId, deadline.Token);
        await process.WaitForExitAsync(deadline.Token);
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task LargeCommandUsesStdinWithoutExceedingWindowsArgumentLimit()
    {
        var root = Root();
        await using var jobs = new LocalShellJobs(root);
        var command = "#" + new string('x', 50000) + (OperatingSystem.IsLinux() ? "\necho 'large command accepted'" : "\nWrite-Output 'large command accepted'");
        var result = await jobs.ExecuteAsync(command, root, 20000, false, TestContext.Current.CancellationToken);
        Assert.Equal("succeeded", result.State);
        Assert.Contains("large command accepted", result.Output);
    }

    [Fact]
    public async Task InvalidPathsAndBudgetsDoNotCreateJobs()
    {
        await using var jobs = new LocalShellJobs(Root());
        await Assert.ThrowsAsync<ArgumentException>(() => jobs.ExecuteAsync("test", "relative", 10, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.ExecuteAsync("test", Root(), 295001, false, TestContext.Current.CancellationToken));
        Assert.Empty(jobs.List());
    }
}
