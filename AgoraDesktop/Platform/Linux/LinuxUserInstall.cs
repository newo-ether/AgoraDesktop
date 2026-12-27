using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static Agora.Execution.LinuxFileSystem;

namespace AgoraDesktop;

// The standard desktop entry is also the per-user install registration.
// System packages never write it. Filo, chat data and keys have separate owners.
internal sealed class LinuxUserInstall
{
    private const string Receipt = "X-Agora-Install-Path=";
    private readonly string entry;
    private readonly string source;
    private readonly string home;

    internal LinuxUserInstall(string source, string home, string data)
    {
        this.home = Absolute(home);
        this.source = Absolute(source);
        entry = Path.Combine(Absolute(data), "applications", "com.newoether.AgoraDesktop.desktop");
    }

    internal string DefaultPath => Path.Combine(home, ".local", "opt", "agora-desktop");

    private static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("Choose an absolute folder without control characters.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal string? Registered()
    {
        CheckRegularPath(entry);
        if (!File.Exists(entry) && !Directory.Exists(entry)) return null;
        if (File.Exists(entry) && new FileInfo(entry).Length < 64 * 1024)
        {
            var line = File.ReadLines(entry).FirstOrDefault(l => l.StartsWith(Receipt, StringComparison.Ordinal));
            if (line != null)
            {
                var path = Absolute(Encoding.UTF8.GetString(Convert.FromBase64String(line[Receipt.Length..])));
                if (File.ReadAllText(entry) == Launcher(path)) return path;
            }
        }
        throw new IOException($"The existing launcher belongs to another installation or has been edited: {entry}");
    }

    internal static string Launcher(string path)
    {
        // GIO checks the first executable before expanding percent escapes.
        // Use the same fixed, shell-free launcher as our Linux process host so
        // directories containing a literal '%' work with desktop field codes.
        var program = Path.Combine(path, "AgoraDesktop")
            .Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\u0060", "\\\u0060").Replace("$", "\\$")
            .Replace("\\", "\\\\").Replace("%", "%%");
        var icon = Path.Combine(path, "agora.png").Replace("\\", "\\\\");
        return $"""
            [Desktop Entry]
            Type=Application
            Name=Agora Desktop
            Comment=Chat with AI assistants
            Exec=/usr/bin/setsid -- "{program}"
            Icon={icon}
            Terminal=false
            Categories=Utility;
            StartupWMClass=AgoraDesktop
            Actions=Uninstall;
            {Receipt}{Convert.ToBase64String(Encoding.UTF8.GetBytes(path))}

            [Desktop Action Uninstall]
            Name=Uninstall Agora Desktop
            Name[zh_CN]=卸载 Agora Desktop
            Exec=/usr/bin/setsid -- "{program}" --uninstall
            """.Replace("\r\n", "\n") + "\n";
    }

    private static string Sibling(string directory, string operation) =>
        Path.Combine(Path.GetDirectoryName(directory)!, ".agora-" + operation + "-" + Guid.NewGuid().ToString("N"));

    // A self-contained .NET app can load assemblies even while displaying its
    // final dialog. Never move the directory that backs the uninstaller itself.
    // The independent setup payload and its cancellation UI use the same path.
    internal int? RunFromInstalledCopy(bool quiet)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (Registered() != source) return null;
        var inventory = new LinuxInstallFiles(source);
        var stage = Sibling(source, "uninstaller");
        Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            inventory.CopyTo(stage, linkIfPossible: true);
            var start = new ProcessStartInfo(Path.Combine(stage, "AgoraDesktop"))
            {
                UseShellExecute = false, WorkingDirectory = stage, ArgumentList = { "--uninstall" }
            };
            if (quiet) start.ArgumentList.Add("--yes");
            using var child = Process.Start(start) ?? throw new IOException("Cannot start the uninstaller.");
            child.WaitForExit();
            return child.ExitCode;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    internal string Apply(string? destination, bool uninstall, Mutex instance)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (IsRoot) throw new IOException("Run setup as your desktop user.");
        try
        {
            if (!instance.WaitOne(0)) throw new IOException("Quit Agora Desktop, including its tray icon, before continuing.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
            var lockPath = entry + ".install-lock";
            CheckRegularPath(lockPath);
            // Reuse the advisory lock after interruption. Never unlink an existing path on close.
            using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var registered = Registered();
            var folder = Absolute(destination ?? registered ?? DefaultPath);
            if (registered != null && folder != registered)
                throw new IOException("To change the installation folder, uninstall the existing copy first.");
            if (folder == "/" || folder == home || entry.StartsWith(folder + "/", StringComparison.Ordinal) ||
                (source == folder && !uninstall) || source.StartsWith(folder + "/", StringComparison.Ordinal) ||
                folder.StartsWith(source + "/", StringComparison.Ordinal))
                throw new IOException("Choose a separate, empty installation folder.");
            CheckRegularPath(folder);
            if (uninstall)
            {
                if (registered == null) throw new IOException("No per-user installation was found.");
                var installed = new LinuxInstallFiles(folder);
                // Leave the registration and files intact if another owner edited either one.
                if (Registered() != registered) throw new IOException("The launcher changed.");
                var retiring = Sibling(folder, "removing");
                Directory.Move(folder, retiring);
                try { File.Delete(entry); }
                catch { Directory.Move(retiring, folder); throw; }
                installed.RemoveFrom(retiring);
                return folder;
            }
            Install(folder, registered != null);
            return folder;
        }
        finally { instance.ReleaseMutex(); }
    }

    private void Install(string folder, bool upgrade)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var payload = new LinuxInstallFiles(source);
        var existing = Directory.Exists(folder);
        var old = upgrade ? new LinuxInstallFiles(folder) : null;
        if (!upgrade && (File.Exists(folder) || existing && Directory.EnumerateFileSystemEntries(folder).Any()))
            throw new IOException("The selected location is occupied. Choose an empty folder.");
        var id = Guid.NewGuid().ToString("N");
        var pending = entry + ".new-" + id;
        var stage = Sibling(folder, "installing");
        Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        bool swapped = false;
        try
        {
            payload.CopyTo(stage);
            if (!upgrade)
            {
                using var file = new StreamWriter(new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None));
                file.Write(Launcher(folder));
            }
            if (Registered() != (upgrade ? folder : null)) throw new IOException("The launcher changed during setup.");
            if (existing)
            {
                if (old == null && Directory.EnumerateFileSystemEntries(folder).Any())
                    throw new IOException("The selected location is no longer empty.");
                Exchange(stage, folder);
            }
            else Directory.Move(stage, folder);
            swapped = true;
            try
            {
                if (old != null && new LinuxInstallFiles(stage).Identity != old.Identity)
                    throw new IOException("The previous installation changed during setup.");
                if (!upgrade) File.Move(pending, entry, overwrite: false);
            }
            catch
            {
                if (existing) Exchange(stage, folder);
                else Directory.Move(folder, stage);
                swapped = false;
                throw;
            }
        }
        finally
        {
            File.Delete(pending);
            // A verified former install is removed by inventory below. The only
            // recursive cleanup is our own unpublished, randomly named copy.
            if (!swapped && Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
        if (old != null) old.RemoveFrom(stage);
        else if (existing) Directory.Delete(stage);
    }

    private static void Exchange(string left, string right)
    {
        // Same parent and filesystem. No point at which a previous installation
        // goes missing if setup is interrupted or a directory rename fails.
        if (RenameAt2(-100, left, -100, right, 2) != 0)
            throw new IOException("Atomic upgrade is unavailable in this folder.",
                new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldAt, string oldName, int newAt, string newName, uint flags);
}
