using System;
using System.Threading;
using System.Threading.Tasks;

namespace AgoraDesktop;

// The UI owns the native picker. Once it returns, keep the runtime available
// through preview disposal and any confirmed import, export or deletion.
internal sealed class ArchiveActivity
{
    private TaskCompletionSource? active;
    private MaterialPageDialog? dialog;
    private bool closing;
    private Picker? picker;
    private readonly CancellationTokenSource stopReports = new();
    private int readers;
    private TaskCompletionSource? reportsIdle;
    private Exception? exitFailure;

    public bool Busy => picker != null || active != null;
    public bool Closing => closing;

    // Reads must not block navigation. Shutdown must still join every loader
    // before closing the same SQLite store, including a superseded read.
    public async Task ReadReportAsync(Func<CancellationToken, Task> read)
    {
        if (closing) return;
        if (readers++ == 0) reportsIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await read(stopReports.Token); }
        finally
        {
            if (--readers == 0)
            {
                var settled = reportsIdle!;
                reportsIdle = null;
                settled.TrySetResult();
            }
        }
    }

    // A picker blocks a second picker and settings navigation. Unlike archive
    // work, an unanswered native dialog must not delay process shutdown.
    public IDisposable? TryPick() => closing || Busy ? null : picker = new Picker(this);

    private sealed class Picker(ArchiveActivity owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner.picker == this) owner.picker = null;
        }
    }

    public async Task RunAsync(Func<Task> work, IDisposable? owner = null)
    {
        if (closing || active != null || !ReferenceEquals(picker, owner)) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        active = completion;
        try { await work(); }
        catch (Exception error) when (closing) { exitFailure ??= error; throw; }
        finally
        {
            active = null;
            completion.TrySetResult();
        }
    }

    public async Task<string?> ShowAsync(MaterialPageDialog next, Func<Task<string?>> show)
    {
        if (closing || dialog != null) return null;
        dialog = next;
        try { return await show(); }
        finally { dialog = null; }
    }

    public async Task CloseAsync()
    {
        var settled = active?.Task ?? Task.CompletedTask;
        var reports = reportsIdle?.Task ?? Task.CompletedTask;
        if (!closing)
        {
            closing = true;
            stopReports.Cancel();
            dialog?.FinishForExit();
        }
        await Task.WhenAll(settled, reports);
        if (exitFailure != null) throw new InvalidOperationException("Archive operation failed during shutdown.", exitFailure);
    }
}
