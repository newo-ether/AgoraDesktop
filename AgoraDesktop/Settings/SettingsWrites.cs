using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace AgoraDesktop;

// Enter on the UI thread before starting a write. Native pickers never own a
// write. A confirmation owns a slot until its decision and any commit settle.
internal sealed class SettingsWrites
{
    private int running;
    private bool closing;
    private TaskCompletionSource? idle;
    private Exception? failure;
    private MaterialPageDialog? confirmation;

    public Task Pending => idle?.Task ?? Task.CompletedTask;

    private readonly HashSet<SettingsTextSave> edits = [];

    public void Track(SettingsTextSave edit) => edits.Add(edit);
    public void Untrack(SettingsTextSave edit) => edits.Remove(edit);
    public void FlushEdits()
    {
        foreach (var edit in edits.ToArray()) edit.Flush();
    }

    public void ReportEditFailure(Exception error, ISettingsSurface surface)
    {
        if (closing) failure ??= error;
        else surface.Notice(error.Message);
    }

    public async Task<bool> DeleteAsync(ISettingsSurface surface, DesktopSettingsPage page,
        SettingsConfirmation question, Func<Task<bool>> remove)
    {
        if (closing || confirmation != null || !surface.IsCurrent(page)) return false;
        bool deleted = false;
        await RunAsync(async () =>
        {
            confirmation = question.Dialog;
            try { if (!await question.ShowAsync(surface.ShowAsync)) return; }
            finally { confirmation = null; }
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
        FlushEdits();
        var pending = Pending;
        confirmation?.FinishForExit();
        await pending;
        if (failure != null) throw new InvalidOperationException("Settings write failed during shutdown.", failure);
    }
}
