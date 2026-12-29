using System;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace AgoraDesktop;

// Enter on the UI thread before starting a write. Native pickers never own a
// write. A confirmation owns a slot until its decision and any commit settle.
internal sealed class SettingsWrites
{
    private int running;
    private bool closing;
    private TaskCompletionSource? idle;
    private Exception? failure;
    private WebPageDialog? confirmation;

    public Task Pending => idle?.Task ?? Task.CompletedTask;

    public async Task<bool> DeleteAsync(ISettingsSurface surface, DesktopSettingsPage page,
        Func<Func<WebPageDialog, Control, Task<string?>>, Task<bool>> ask, Func<Task<bool>> remove)
    {
        if (closing || confirmation != null || !surface.IsCurrent(page)) return false;
        async Task<string?> Present(WebPageDialog dialog, Control focus)
        {
            if (closing || confirmation != null) return null;
            confirmation = dialog;
            try { return await surface.ShowAsync(dialog, focus); }
            finally { confirmation = null; }
        }

        bool deleted = false;
        await RunAsync(async () =>
        {
            if (!await ask(Present)) return;
            // A confirmed decision survives navigation and shutdown. Only UI
            // feedback depends on the original page still being mounted.
            deleted = await remove();
            if (!deleted && surface.IsCurrent(page)) surface.Notice(UiText.Get("Failed to submit. Please try again."));
        });
        return deleted;
    }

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
        var pending = Pending;
        confirmation?.FinishForExit();
        await pending;
        if (failure != null) throw new InvalidOperationException("Settings write failed during shutdown.", failure);
    }
}
