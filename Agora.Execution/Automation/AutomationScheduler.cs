using Agora.Storage;

namespace Agora.Execution;

// Share only the admission gate with provider publication and archive imports.
// Never run an asynchronous callback or observer while holding the gate.
internal sealed class AutomationScheduler(AutomationStore automation, object automationGate, TimeProvider automationClock,
    Func<ScheduledAgentTask, DateTimeOffset, Task<Task?>> beginTask,
    Func<ConversationLoop, DateTimeOffset, Task<Task?>> beginLoop)
{
    private readonly Dictionary<string, Task> automationRuns = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource automationStop = new();
    private Task automationPump = Task.CompletedTask;
    public string? AutomationError { get; private set; }
    public event Action<AutomationFailure>? AutomationFailed;
    private readonly object failureGate = new();
    private readonly Dictionary<string, AutomationFailure> pendingFailures = new(StringComparer.Ordinal);

    internal void ReportAutomationFailure(string key, Exception error)
    {
        if (automationStop.IsCancellationRequested && error is OperationCanceledException) return;
        var now = automationClock.GetUtcNow();
        var failure = new AutomationFailure(key, error.GetType().Name, now);
        bool notify;
        lock (failureGate)
        {
            AutomationError = failure.Code;
            if (pendingFailures.TryGetValue(key, out var pending) && pending.Code == failure.Code) return;
            try { notify = automation.RecordFailure(failure); }
            catch (Exception)
            {
                // A failed storage operation may make its own diagnostic temporarily
                // unwritable. Retry on the next tick even if that tick has no work.
                pendingFailures[key] = failure;
                notify = true;
            }
        }
        if (notify)
        {
            try { AutomationFailed?.Invoke(failure); }
            catch (Exception) { return; } // A detached observer cannot interrupt scheduling.
        }
    }

    private void FlushAutomationFailures()
    {
        lock (failureGate)
        {
            if (pendingFailures.Count == 0) return;
            foreach (var failure in pendingFailures.Values.ToArray())
            {
                try { automation.RecordFailure(failure); }
                catch (Exception) { return; }
                pendingFailures.Remove(failure.Key);
            }
        }
    }

    internal CancellationToken Token => automationStop.Token;
    internal bool HasRuns
    {
        get { lock (automationGate) return automationRuns.Count != 0; }
    }

    internal void Start()
    {
        automationPump = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(automationStop.Token).ConfigureAwait(false))
                    try { await TickAutomationAsync().ConfigureAwait(false); }
                    catch (Exception error) { ReportAutomationFailure("scheduler", error); }
            }
            catch (OperationCanceledException) when (automationStop.IsCancellationRequested) { }
        });
    }

    internal async Task TickAutomationAsync()
    {
        if (automationStop.IsCancellationRequested) return;
        FlushAutomationFailures();
        var now = automationClock.GetUtcNow();
        foreach (var task in automation.Tasks.Where(value => value.Enabled && value.NextFireAt <= now))
            await LaunchAutomationAsync("task:" + task.Id, () => beginTask(task, now)).ConfigureAwait(false);
        foreach (var loop in automation.Loops.Where(value => value.Active && value.NextFireAt <= now))
            await LaunchAutomationAsync("loop:" + loop.ConversationId, () => beginLoop(loop, now)).ConfigureAwait(false);
    }

    internal async Task LaunchAutomationAsync(string key, Func<Task<Task?>> begin, bool manual = false)
    {
        TaskCompletionSource reserved;
        lock (automationGate)
        {
            if (automationStop.IsCancellationRequested || automationRuns.ContainsKey(key) || automationRuns.Count >= 2) return;
            reserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            automationRuns.Add(key, reserved.Task);
        }
        try
        {
            var pending = await begin().ConfigureAwait(false);
            _ = CompleteAsync(pending);
        }
        catch (Exception error)
        {
            lock (automationGate) automationRuns.Remove(key);
            reserved.TrySetResult();
            ReportAutomationFailure(key, error);
            if (manual) throw;
        }
        async Task CompleteAsync(Task? pending)
        {
            try { if (pending is not null) await pending.ConfigureAwait(false); }
            catch (Exception error) { ReportAutomationFailure(key, error); }
            finally { lock (automationGate) automationRuns.Remove(key); reserved.TrySetResult(); }
        }
    }

    internal async Task StopAutomationPumpAsync()
    {
        await automationStop.CancelAsync().ConfigureAwait(false);
        await automationPump.ConfigureAwait(false);
    }
    internal async Task AwaitAutomationAsync()
    {
        Task[] pending;
        lock (automationGate) pending = automationRuns.Values.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        FlushAutomationFailures();
        automationStop.Dispose();
    }
}
