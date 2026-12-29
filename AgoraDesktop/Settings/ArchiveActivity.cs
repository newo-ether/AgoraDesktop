using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// The UI owns the native picker. Once it returns, keep the runtime available
// through preview disposal and any confirmed import, export or deletion.
internal sealed class ArchiveActivity
{
    private TaskCompletionSource? active;
    private WebPageDialog? dialog;
    private bool closing;
    private Picker? picker;

    public bool Busy => picker != null || active != null;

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

    public async Task RunAsync(Func<Task> work)
    {
        if (closing || active != null) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        active = completion;
        try { await work(); }
        finally
        {
            active = null;
            completion.TrySetResult();
        }
    }

    public async Task<string?> ShowAsync(WebPageDialog next, Func<Task<string?>> show)
    {
        if (closing) return null;
        dialog = next;
        try { return await show(); }
        finally { dialog = null; }
    }

    public Task CloseAsync()
    {
        closing = true;
        var settled = active?.Task ?? Task.CompletedTask;
        dialog?.FinishForExit();
        return settled;
    }
}
