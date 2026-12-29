using System;
using System.Diagnostics;
using System.Threading;

namespace AgoraDesktop;

// Only the two positive replies are valid on the activation channel.
internal enum ActivationResult { Absent, Restored = 1, Exiting = 2, Failed, Interrupted }

internal static class DesktopInstance
{
    // Mutex ownership is thread-affine. Stay on the entry thread through the whole UI lifetime.
    internal static bool Start(Mutex instance, Func<ActivationResult> activate, Action run)
    {
        var unavailable = Stopwatch.StartNew();
        bool handoff = false;
        int wait = 0;
        while (!Take(instance, wait))
        {
            switch (activate())
            {
                case ActivationResult.Restored: return true;
                case ActivationResult.Exiting:
                    // Closing may wait on accepted writes for any length of time. Wait for actual
                    // release, but re-probe in case a different launcher wins the next generation.
                    handoff = true;
                    break;
                case ActivationResult.Failed:
                    if (!Take(instance, 0)) return false;
                    return RunOwner();
                default:
                    // Startup, or the short interval between tray removal and mutex release.
                    if (!handoff && unavailable.Elapsed >= TimeSpan.FromSeconds(15)) return false;
                    break;
            }
            wait = Math.Clamp(wait * 2, 10, 500);
        }
        return RunOwner();

        bool RunOwner()
        {
            try
            {
                // Some older builds own a tray endpoint but predate the mutex.
                switch (activate())
                {
                    case ActivationResult.Absent: run(); return true;
                    case ActivationResult.Restored: return true;
                    default: return false;
                }
            }
            finally { instance.ReleaseMutex(); }
        }
    }

    private static bool Take(Mutex instance, int timeout)
    {
        try { return instance.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }
}
