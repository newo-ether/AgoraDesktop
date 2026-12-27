using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace Agora.Execution.FiloManagement;

[SupportedOSPlatform("windows")]
internal static class FiloWindowsState
{
    internal static string Program => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Filo");
    private static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Filo");
    internal static string CurrentSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw new UnauthorizedAccessException();
        }
    }

    internal static FiloStatus Inspect()
    {
        var state = Query();
        var manifestPath = Path.Combine(Program, "manifest.json");
        if (state == FiloState.NotInstalled && !File.Exists(manifestPath))
            return new(state, "", ReadSources());
        if (state == FiloState.NotInstalled || !IsOwned() || !File.Exists(manifestPath) ||
            File.GetAttributes(Program).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(manifestPath).HasFlag(FileAttributes.ReparsePoint))
            return new(FiloState.Unrecognized, "", []);

        using var input = File.OpenRead(manifestPath);
        var info = WindowsFiloArchive.ReadManifest(input);
        return new(state, info.Revision, ReadSources(), info.Modified, info.Managed);
    }

    private static bool IsOwned()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Filo");
        using var parameters = service?.OpenSubKey("Parameters");
        return Same(service?.GetValue("ObjectName"), "LocalSystem") &&
               Same(service?.GetValue("ImagePath"), Path.Combine(Program, "bin", "nssm.exe")) &&
               Same(parameters?.GetValue("Application"), Path.Combine(Program, "bin", "filo.exe")) &&
               Same(parameters?.GetValue("AppDirectory"), Program);

        static bool Same(object? value, string expected) =>
            value is string name && expected.Equals(name.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);
    }

    // The worker publishes these IDs to its selected account. Never read the privileged
    // gateway config, tokens or native registrations to populate a Settings screen.
    private static string[] ReadSources()
    {
        string sid = CurrentSid;
        var directory = Path.Combine(Data, "agents", sid);
        var path = Path.Combine(directory, "config.json");
        if (!File.Exists(path)) return [];
        foreach (string item in new[] { Data, Path.Combine(Data, "agents"), directory, path })
            if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var file = File.OpenRead(path);
        using var data = JsonDocument.Parse(FiloPackage.ReadBounded(file, 256 * 1024));
        var worker = data.RootElement;
        if (worker.GetProperty("desktopSid").GetString() != sid) throw new UnauthorizedAccessException();
        if (!worker.TryGetProperty("sources", out var list)) return ["codex-desktop"];
        return FiloClients.Canonical(list.EnumerateArray().Select(x => x.GetString() ?? ""));
    }

    private static FiloState Query()
    {
        const int missing = 1060;
        var scm = OpenSCManager(null, null, 1);
        if (scm == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenService(scm, "Filo", 4);
            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == missing) return FiloState.NotInstalled;
                throw new Win32Exception(error);
            }
            try
            {
                if (!QueryServiceStatus(service, out var status)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return status.State switch
                {
                    1 => FiloState.Stopped,
                    4 => FiloState.Running,
                    _ => FiloState.Busy
                };
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Controls, Exit, Code, Checkpoint, Hint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(nint service, out Status status);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint service);
}
