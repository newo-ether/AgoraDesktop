using System;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace AgoraDesktop;

// A page rebuild does not cancel a click. Queue only the synchronous catalog
// commits in click order, reserving their shutdown slots before the first await.
internal sealed class ModelEdits(IProviderSettingsHost host)
{
    private Task tail = Task.CompletedTask;

    internal async Task<T> CommitAsync<T>(Func<T> write)
    {
        var previous = tail;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tail = done.Task;
        try
        {
            T result = default!;
            await host.Writes.RunAsync(async () =>
            {
                await previous;
                result = await Task.Run(write);
            });
            return result;
        }
        finally { done.SetResult(); }
    }

    internal async Task SaveAsync(DesktopSettingsPage page, MaterialPageDialog dialog, Action commit,
        string outcome, Action<Exception> failed, string? previous = null, string? current = null)
    {
        if (!dialog.CanDismiss || !dialog.Section.IsHitTestVisible || !host.IsCurrent(page)) return;
        var focus = TopLevel.GetTopLevel(dialog)?.FocusManager?.GetFocusedElement();
        dialog.CanDismiss = false;
        dialog.Section.IsEnabled = false;
        Exception? failure = null;
        try { await CommitAsync(() => { commit(); return true; }); }
        catch (Exception error) { failure = error; }
        if (failure == null && !host.Closing) host.ModelsChanged(previous, current);
        if (!host.IsCurrent(page) || !dialog.IsLoaded || dialog.Completion.IsCompleted) return;
        dialog.CanDismiss = true;
        if (failure == null) dialog.Dismiss(outcome);
        else
        {
            dialog.Section.IsEnabled = true;
            failed(failure);
            if (dialog.Section.IsHitTestVisible) focus?.Focus();
        }
    }
}
