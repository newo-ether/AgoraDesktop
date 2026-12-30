using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// A settings page can go away before a confirmed grant or review finishes.
// The window keeps these actions alive until their storage calls settle.
internal sealed class PeerSettingsActions
{
    private int running;
    private TaskCompletionSource? idle;
    private MaterialPageDialog? dialog;
    private bool closing;
    private Exception? exitFailure;

    public Task Pending => idle?.Task ?? Task.CompletedTask;
    public bool Closing => closing;

    public async Task RunAsync(Func<Task> action)
    {
        if (closing) return;
        if (running++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await action(); }
        catch (Exception error) when (closing) { exitFailure ??= error; }
        finally
        {
            if (--running == 0)
            {
                var settled = idle!;
                idle = null;
                settled.TrySetResult();
            }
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
        closing = true;
        var pending = Pending;
        dialog?.FinishForExit();
        await pending;
        if (exitFailure != null) throw new InvalidOperationException("Peer action failed during shutdown.", exitFailure);
    }
}
