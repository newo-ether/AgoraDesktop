using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// UI-thread state. Showing a window, draining writes and closing windows can all
// synchronously dispatch another activation or shutdown request.
internal sealed class DesktopExit(Func<Task> drain, Action shutdown, Action<string> report)
{
    private Task<bool>? attempt;
    private bool drained;

    internal bool Started => attempt != null;
    internal bool CanClose { get; private set; }

    internal ActivationResult Activate(Action restore)
    {
        if (Started)
        {
            RetryShutdownIfNeeded();
            return !CanClose && attempt is { IsCompleted: true } ? ActivationResult.Failed : ActivationResult.Exiting;
        }
        bool restored = Try("activate", restore);
        if (Started) return ActivationResult.Exiting;
        return restored ? ActivationResult.Restored : ActivationResult.Failed;
    }

    internal Task<bool> RequestAsync()
    {
        if (attempt != null && (!attempt.IsCompleted || CanClose)) return attempt;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        attempt = completion.Task;
        _ = FinishAsync(completion);
        return completion.Task;
    }

    // Shutdown can fail before Avalonia dispatches Exit. Keep the tray available
    // for another request in that case, without ever re-opening a drained window.
    internal void RetryShutdownIfNeeded()
    {
        if (!CanClose && attempt is { IsCompleted: true }) _ = RequestAsync();
    }

    private async Task FinishAsync(TaskCompletionSource<bool> completion)
    {
        bool success = true;
        if (!drained)
        {
            try { await drain(); }
            catch (Exception error)
            {
                success = false;
                Report("drain", error);
            }
            drained = true;
        }
        CanClose = true;
        if (!Try("shutdown", shutdown)) CanClose = false;
        completion.SetResult(success && CanClose);
    }

    internal bool Try(string stage, Action action)
    {
        try { action(); return true; }
        catch (Exception error)
        {
            Report(stage, error);
            return false;
        }
    }

    private void Report(string stage, Exception error)
    {
        try { report(stage + ": " + error.GetType().Name); }
        catch (Exception loggingError)
        {
            // A broken trace listener must not interrupt the remaining cleanup.
            System.Diagnostics.Debug.WriteLine("Desktop diagnostics: " + loggingError.GetType().Name);
        }
    }
}
