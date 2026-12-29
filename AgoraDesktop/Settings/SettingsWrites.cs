using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// Enter on the UI thread before starting a file write. Native pickers and
// unanswered dialogs do not own a write and must not hold up shutdown.
internal sealed class SettingsWrites
{
    private int running;
    private bool closing;
    private TaskCompletionSource? idle;
    private Exception? failure;

    public async Task RunAsync(Func<Task> write)
    {
        if (closing) throw new OperationCanceledException();
        if (running++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await write(); }
        catch (Exception error) when (closing && error is not OperationCanceledException)
        {
            failure ??= error;
            throw;
        }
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

    public async Task CloseAsync()
    {
        closing = true;
        if (idle != null) await idle.Task;
        if (failure != null) throw new InvalidOperationException("Settings write failed during shutdown.", failure);
    }
}
