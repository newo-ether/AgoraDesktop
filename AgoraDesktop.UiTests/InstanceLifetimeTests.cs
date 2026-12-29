namespace AgoraDesktop.UiTests;

internal static class InstanceLifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static string UniqueName() => "test-" + Guid.NewGuid().ToString("N");

    private static void Check(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    internal static async Task RunAsync()
    {
        CheckOwner();
        await CheckHandoffAsync();
        await CheckExitAsync();
#if !AGORA_LINUX_PACKAGE
        CheckWindowsReplies();
#endif
#if !AGORA_WINDOWS_PACKAGE
        await CheckPipeAsync();
#endif
    }

    private static void CheckOwner()
    {
        using var instance = new Mutex(false, UniqueName());
        int starts = 0;
        Check(DesktopInstance.Start(instance, () => ActivationResult.Restored, () => starts++) && starts == 0,
            "A legacy owner predating the mutex is restored");
        Check(!DesktopInstance.Start(instance, () => ActivationResult.Failed, () => starts++) && starts == 0,
            "An ambiguous activation is not permission to launch another host");
        try
        {
            DesktopInstance.Start(instance, () => ActivationResult.Absent, () => throw new IOException());
            throw new InvalidOperationException("Startup exception was lost");
        }
        catch (IOException)
        {
            var acquired = Task.Factory.StartNew(() =>
            {
                if (!instance.WaitOne(0)) return false;
                instance.ReleaseMutex();
                return true;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check(acquired.GetAwaiter().GetResult(), "A failed launch releases the mutex");
        }
    }

    private static async Task CheckHandoffAsync()
    {
        string name = UniqueName();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var requested = new CountdownEvent(2);
        using var restored = new ManualResetEventSlim();
        int starts = 0;
        bool draining = true;
        var owner = Task.Factory.StartNew(() =>
        {
            using var instance = new Mutex(false, name);
            instance.WaitOne();
            try
            {
                held.Set();
                if (!release.Wait(Limit)) throw new TimeoutException("Owner release");
                Volatile.Write(ref draining, false);
            }
            finally { instance.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using var client = new Mutex(false, name);
        Task<bool> Restart() => Task.Factory.StartNew(() =>
        {
            bool first = true;
            using var contender = new Mutex(false, name);
            return DesktopInstance.Start(contender, () =>
            {
                if (Volatile.Read(ref draining))
                {
                    if (first) requested.Signal();
                    first = false;
                    return ActivationResult.Exiting;
                }
                if (Volatile.Read(ref starts) == 0) return ActivationResult.Absent;
                restored.Set();
                return ActivationResult.Restored;
            }, () =>
            {
                Interlocked.Increment(ref starts);
                if (!restored.Wait(Limit)) throw new TimeoutException("New owner not activated");
            });
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<bool> restart, another;
        try
        {
            if (!held.Wait(Limit)) throw new TimeoutException("Owner startup");
            Check(DesktopInstance.Start(client, () => ActivationResult.Restored, () => starts++) && starts == 0,
                "A running owner acknowledges activation without another host");
            restart = Restart();
            another = Restart();
            if (!requested.Wait(Limit)) throw new TimeoutException("Activation during drain");
            Check(!restart.IsCompleted && !another.IsCompleted && starts == 0,
                "An exiting owner keeps both contenders behind its mutex");
        }
        finally { release.Set(); }
        await owner.WaitAsync(Limit);
        Check(await restart.WaitAsync(Limit) && await another.WaitAsync(Limit) && starts == 1 && restored.IsSet,
            "After release exactly one contender takes over and the other activates it");
    }

    private static async Task CheckExitAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reentered = null;
        int drains = 0, shutdowns = 0, shown = 0;
        List<string> errors = [];
        DesktopExit exit = null!;
        exit = new DesktopExit(async () =>
        {
            ++drains;
            reentered = exit.RequestAsync();
            await gate.Task;
            throw new IOException("private text");
        }, () =>
        {
            ++shutdowns;
            if (!exit.CanClose) throw new InvalidOperationException("Closure still blocked");
            if (shutdowns == 1) throw new IOException("more private text");
        }, errors.Add);
        Check(exit.Activate(() => ++shown) == ActivationResult.Restored && shown == 1, "Restoration confirms actual UI work");
        Check(exit.Activate(() => _ = exit.RequestAsync()) == ActivationResult.Exiting,
            "Exit re-entered from showing the window changes the activation reply");
        var first = exit.RequestAsync();
        Check(ReferenceEquals(first, reentered) && !first.IsCompleted && !exit.CanClose && drains == 1,
            "Re-entrant exit shares the in-flight drain");
        Check(exit.Activate(() => ++shown) == ActivationResult.Exiting && shown == 1 && shutdowns == 0,
            "Draining does not reopen a closing window");
        gate.SetResult();
        Check(!await first.WaitAsync(Limit) && shutdowns == 1 && !exit.CanClose,
            "A failed drain still attempts shutdown and a failed shutdown allows retry");
        Check(errors.SequenceEqual(["drain: IOException", "shutdown: IOException"]),
            "Failures report only the stage and exception type");
        Check(exit.Activate(() => ++shown) == ActivationResult.Exiting && shown == 1 &&
            exit.CanClose && shutdowns == 2 && drains == 1, "A retry shuts down without reopening or draining twice");
        await exit.RequestAsync();
        Check(shutdowns == 2, "Successful shutdown is idempotent");

        int releases = 0;
        var broken = new DesktopExit(() => throw new IOException(), () => ++releases, _ => throw new IOException());
        Check(!await broken.RequestAsync().WaitAsync(Limit) && releases == 1,
            "A synchronous drain and diagnostic failure cannot skip final shutdown");
    }

#if !AGORA_LINUX_PACKAGE
    private static void CheckWindowsReplies()
    {
        int clicks = 0;
        bool Click() { clicks++; return true; }
        Check(TrayIconHost.InterpretReply(false, 0, Click) == ActivationResult.Interrupted &&
              TrayIconHost.InterpretReply(true, 99, Click) == ActivationResult.Failed &&
              TrayIconHost.InterpretReply(true, (nuint)ActivationResult.Exiting, Click) == ActivationResult.Exiting &&
              TrayIconHost.InterpretReply(true, (nuint)ActivationResult.Restored, Click) == ActivationResult.Restored &&
              clicks == 0, "Timeout, malformed and current Windows replies never trigger a fallback click");
        Check(TrayIconHost.InterpretReply(true, 0, Click) == ActivationResult.Restored && clicks == 1,
            "Only an old Windows reply uses the legacy simulated click");
    }
#endif

#if !AGORA_WINDOWS_PACKAGE
    private static async Task CheckPipeAsync()
    {
        string name = UniqueName();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        using var server = new LinuxActivationPipe(name, false, async token =>
        {
            requested.TrySetResult();
            await permit.Task.WaitAsync(token);
            return ++requests == 1 ? ActivationResult.Exiting : ActivationResult.Restored;
        });
        var first = Task.Run(() => LinuxActivationPipe.Request(name, false));
        await requested.Task.WaitAsync(Limit);
        Check(!first.IsCompleted, "Pipe connection alone does not acknowledge activation");
        permit.SetResult();
        Check(await first.WaitAsync(Limit) == ActivationResult.Exiting &&
            LinuxActivationPipe.Request(name, false) == ActivationResult.Restored,
            "One-byte replies preserve exiting and restored across connections");
        server.Dispose();
        await server.Completion.WaitAsync(Limit);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource<ActivationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string interrupted = UniqueName();
        using var closing = new LinuxActivationPipe(interrupted, false, token =>
        {
            pending.TrySetResult();
            return stalled.Task.WaitAsync(token);
        });
        var interruptedClient = Task.Run(() => LinuxActivationPipe.Request(interrupted, false));
        await pending.Task.WaitAsync(Limit);
        closing.Dispose();
        await closing.Completion.WaitAsync(Limit);
        Check(await interruptedClient.WaitAsync(Limit) == ActivationResult.Interrupted,
            "Shutdown before a reply never masquerades as an old server");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string oldName = UniqueName();
        using var legacy = new LinuxActivationPipe(oldName, true, _ =>
        {
            opened.TrySetResult();
            return Task.FromResult(ActivationResult.Restored);
        });
        Check(LinuxActivationPipe.Request(oldName, true) == ActivationResult.Restored,
            "An isolated connect-only legacy activation is accepted");
        await opened.Task.WaitAsync(Limit);
        legacy.Dispose();
        await legacy.Completion.WaitAsync(Limit);
    }
#endif
}
