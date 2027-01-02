using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Agora.Execution.FiloManagement;

[SupportedOSPlatform("windows")]
internal sealed class WindowsFiloDriver : FiloDriver
{
    private static FiloPayload Verified(WindowsFiloArchive package)
    {
        if (!package.Identity.Managed) throw new InvalidDataException("This version lacks the management protocol.");
        return new(package.Archive, package.Identity.Revision, package.Identity.Ancestors);
    }

    internal override Task<FiloStatus> InspectAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return Task.FromResult(Environment.Is64BitOperatingSystem
            ? FiloWindowsState.Inspect() : new FiloStatus(FiloState.Unsupported, "", []));
    }

    internal override Task<FiloPayload> InstalledAsync(string revision, CancellationToken cancel) =>
        Task.FromResult(Verified(WindowsFiloArchive.Installed(FiloWindowsState.Program, revision)));

    internal override Task<FiloPayload?> BundledAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var packed = typeof(WindowsFiloDriver).Assembly.GetManifestResourceStream("FiloWindows.zip.br");
        if (packed != null)
        {
            if (packed.Length is <= 0 or > FiloPackage.MaxArchive) throw new InvalidDataException();
            var data = new byte[(int)packed.Length];
            packed.ReadExactly(data);
            return Task.FromResult<FiloPayload?>(Verified(WindowsFiloArchive.Unpack(data)));
        }
        var content = Embedded("FiloWindows.zip");
        return Task.FromResult(content == null ? null : Verified(WindowsFiloArchive.Verify(content)));
    }

    internal override async Task<FiloPayload> DownloadAsync(FiloReleases releases, FiloRelease release, CancellationToken cancel)
    {
        var bytes = await releases.AssetAsync(release, "checksums.txt", "filo-windows-amd64.zip", cancel)
            .ConfigureAwait(false);
        var payload = Verified(WindowsFiloArchive.Verify(bytes));
        if (payload.Revision != release.Revision) throw new InvalidDataException("Published package does not match its tag.");
        return payload;
    }

    internal override async Task<string[]> DiscoverAsync(FiloPayload payload, CancellationToken cancel)
    {
        var output = await InvokeAsync("Discover", new(FiloState.NotInstalled, "", []), [], payload, cancel)
            .ConfigureAwait(false);
        return FiloClients.Canonical(output.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    internal override async Task ApplyAsync(FiloPlan plan, string[] selection) =>
        _ = await InvokeAsync(plan.Action.ToString(), plan.Before, selection, plan.Payload, CancellationToken.None)
            .ConfigureAwait(false);

    internal override async Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel)
    {
        var value = await InvokeAsync("Pair", expected, [], null, cancel).ConfigureAwait(false);
        var parts = value.Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[1], out int port)) throw new InvalidDataException();
        return new(parts[0], port, parts[2]);
    }

    // A fixed PowerShell resource is the sole entry point. No executable path, code or
    // free-form text from the UI, service manifest or network is interpolated into it.
    internal static string BuildCommand(string action, FiloStatus before, string[] selected, FiloPayload? package,
        string archive, Guid nonce)
    {
        if (action is not ("Validate" or "Discover" or "Pair" or "Install" or "Configure" or "Upgrade" or
            "Start" or "Stop" or "Restart" or "Uninstall") ||
            before.Revision != "" && !FiloPackage.IsRevision(before.Revision) ||
            package != null && !FiloPackage.IsRevision(package.Revision))
            throw new InvalidDataException();
        string script = Encoding.UTF8.GetString(Embedded("FiloWindows.ps1") ?? throw new InvalidDataException());
        return script.Replace("__ACTION__", action)
            .Replace("__USER__", FiloWindowsState.CurrentSid)
            .Replace("__REVISION__", before.Revision)
            .Replace("__CLIENTS__", string.Join(',', FiloClients.Canonical(selected)))
            .Replace("__BEFORE__", string.Join(',', FiloClients.Canonical(before.Clients)))
            .Replace("__FILE__", Convert.ToBase64String(Encoding.UTF8.GetBytes(archive)))
            .Replace("__TARGET__", package?.Revision ?? "")
            .Replace("__HASH__", package?.Digest ?? "")
            .Replace("__PIPE__", nonce.ToString("N"));
    }

    internal static async Task<string> InvokeAsync(string action, FiloStatus before, string[] selected,
        FiloPayload? package, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var nonce = Guid.NewGuid();
        bool elevated = action is not ("Discover" or "Validate");
        using var channel = action == "Pair"
            ? new NamedPipeServerStream("Agora-Filo-" + nonce.ToString("N"), PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous)
            : null;
        var folder = package == null ? null : Directory.CreateTempSubdirectory("AgoraFilo-");
        string archive = folder == null ? "" : Path.Combine(folder.FullName, "Filo.zip");
        try
        {
            if (package != null) await File.WriteAllBytesAsync(archive, package.Content, cancel).ConfigureAwait(false);
            string command = BuildCommand(action, before, selected, package, archive, nonce);
            string args = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            if (args.Length > 31500) throw new InvalidDataException();
            var start = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), args)
            {
                UseShellExecute = elevated,
                WorkingDirectory = Environment.SystemDirectory,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                RedirectStandardOutput = !elevated,
                RedirectStandardError = !elevated
            };
            if (elevated) start.Verb = "runas";
            cancel.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(elevated ? 8 : 2));
            var output = !elevated ? process.StandardOutput.ReadToEndAsync(timeout.Token) : Task.FromResult("");
            var errors = !elevated ? process.StandardError.ReadToEndAsync(timeout.Token) : Task.FromResult("");
            var reply = channel == null ? output : ReadPairAsync(channel, process.Id, timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"Filo operation failed ({process.ExitCode}).");
                await errors.ConfigureAwait(false);
                return await reply.ConfigureAwait(false);
            }
            finally
            {
                if (channel != null && !reply.IsCompleted)
                {
                    await timeout.CancelAsync().ConfigureAwait(false);
                    try { await reply.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Elevation cancelled.", error);
        }
        finally
        {
            if (folder != null)
            {
                try { File.Delete(archive); folder.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<string> ReadPairAsync(NamedPipeServerStream channel, int pid, CancellationToken cancel)
    {
        await channel.WaitForConnectionAsync(cancel).ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(channel.SafePipeHandle, out uint client) || client != pid)
            throw new UnauthorizedAccessException();
        byte[] bytes = new byte[256];
        try
        {
            int length = await channel.ReadAtLeastAsync(bytes, bytes.Length, false, cancel).ConfigureAwait(false);
            if (length == bytes.Length) throw new InvalidDataException();
            return Encoding.ASCII.GetString(bytes, 0, length);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint client);
}
