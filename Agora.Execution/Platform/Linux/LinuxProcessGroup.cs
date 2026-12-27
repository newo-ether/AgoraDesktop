using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Agora.Execution;

// setsid starts each shell as its own session leader. Signal the owned process
// group, including children that kept the output pipes open after the shell quit.
internal sealed class LinuxProcessGroup : IProcessGroup
{
    private Process? leader;
    public void Attach(Process process) => leader = process;
    public void Stop()
    {
        var process = Interlocked.Exchange(ref leader, null);
        if (process is null || process.Id < 2) return;
        if (kill(-process.Id, 9) == 0) return;
        int error = Marshal.GetLastPInvokeError();
        if (error != 3) throw new Win32Exception(error);
        // Cancellation can beat setsid. Terminate this specific child before
        // retrying the group if it detached in between.
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (kill(-process.Id, 9) != 0 && Marshal.GetLastPInvokeError() != 3)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }
    public void Dispose() => Stop();
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int signal);
}
