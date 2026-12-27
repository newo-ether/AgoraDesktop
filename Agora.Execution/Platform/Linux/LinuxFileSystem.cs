using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Agora.Execution;

// Filesystem metadata shared by setup and the local runtime. The Linux statx ABI
// has the same fixed layout on the supported x64 and arm64 architectures.
public static class LinuxFileSystem
{
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Stat
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "geteuid")] internal static extern uint UserId();
    public static bool IsRoot => OperatingSystem.IsLinux() && UserId() == 0;
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    internal static extern int Status(int fd, string path, int flags, uint mask, out Stat stat);

    // Opening a FIFO can hang without a writer. Reject all special nodes and
    // dangling symlinks before the inventory, launcher or lock is opened.
    public static void CheckRegularPath(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        const int currentDirectory = -100, noFollow = 0x100, missing = 2;
        if (Status(currentDirectory, path, noFollow, 0x7ff, out var info) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == missing) return;
            throw new IOException($"Unable to inspect {path}.", new Win32Exception(error));
        }
        if ((info.Mode & 0xf000) is not (0x8000 or 0x4000))
            throw new IOException($"A link or special file occupies an installation path: {path}");
    }
}
