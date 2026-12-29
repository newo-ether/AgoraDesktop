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
