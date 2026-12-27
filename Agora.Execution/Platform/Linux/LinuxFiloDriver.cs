using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agora.Execution.FiloManagement;

[SupportedOSPlatform("linux")]
internal sealed class LinuxFiloDriver : FiloDriver
{
    private static string Data => Agora.Storage.DesktopDataPaths.UserDataDirectory;
    private static string Root => Path.Combine(Data, "Filo");
    private static string Program => Path.Combine(Root, "bin", "filo");
    private static string Receipt => Path.Combine(Root, "install", "current.json");
    private static string Cpu => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "amd64",
        Architecture.Arm64 => "arm64",
        _ => throw new PlatformNotSupportedException()
    };

    private static string[] Clients(JsonElement root, string key) =>
        FiloClients.Canonical(root.GetProperty(key).EnumerateArray().Select(x => x.GetString() ?? ""));

    private static string Text(JsonElement root, string key) =>
        root.GetProperty(key).GetString() ?? throw new InvalidDataException();

    private static FileStream PrivateFile(string path)
    {
        foreach (var dir in new[] { Root, Path.GetDirectoryName(path)! })
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException();
        return ExecutionPlatform.Current.OpenFiloKey(path);
    }

    // Reuse only a private executable matching the installer's receipt. The app never
    // searches PATH for a service manager or runs a command as root on Linux.
    private static (FiloStatus Status, FiloPayload? Program) Local()
    {
        if (!File.Exists(Receipt))
            return (new(File.Exists(Program) ? FiloState.Unrecognized : FiloState.NotInstalled, "", []), null);
        using var source = PrivateFile(Receipt);
        using var doc = JsonDocument.Parse(FiloPackage.ReadBounded(source, 65536));
        var saved = doc.RootElement;
        if (saved.GetProperty("Schema").GetInt32() != 1 || Text(saved, "Data") != Data)
            throw new InvalidDataException();
        var clients = Clients(saved, "Clients");
        if (!saved.GetProperty("Installed").GetBoolean())
            return (new(File.Exists(Program) ? FiloState.Unrecognized : FiloState.NotInstalled, "", clients), null);
        string revision = Text(saved, "Revision");
        if (!FiloPackage.IsRevision(revision)) throw new InvalidDataException();
        using var file = PrivateFile(Program);
        var payload = new FiloPayload(FiloPackage.ReadBounded(file, FiloPackage.MaxArchive), revision, new HashSet<string>());
        if (!payload.Digest.Equals(Text(saved.GetProperty("Files"), "binary"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Filo installation changed.");
        return (new(FiloState.Stopped, revision, clients, saved.GetProperty("Modified").GetBoolean()), payload);
    }

    internal override async Task<FiloStatus> InspectAsync(CancellationToken cancel)
    {
        try
        {
            var (record, binary) = Local();
            if (binary == null) return record;
            using var result = await CommandAsync(binary.Content, ["status"], cancel).ConfigureAwait(false);
            var value = result.RootElement;
            if (!Enum.TryParse<FiloState>(Text(value, "state"), out var state) ||
                state is not (FiloState.Running or FiloState.Stopped or FiloState.Busy) ||
                Text(value, "revision") != record.Revision || !Clients(value, "clients").SequenceEqual(record.Clients))
                return new(FiloState.Unrecognized, "", []);
            return record with { State = state };
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return new(FiloState.Unrecognized, "", []);
        }
    }

    internal override Task<FiloPayload> InstalledAsync(string revision, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var result = Local().Program;
        if (result == null || result.Revision != revision) throw new InvalidDataException();
        return Task.FromResult(result);
    }

    internal override async Task<FiloPayload?> BundledAsync(CancellationToken cancel)
    {
        var data = Embedded("FiloLinux");
        return data == null ? null : await InspectPayloadAsync(data, cancel).ConfigureAwait(false);
    }

    internal override async Task<FiloPayload> DownloadAsync(FiloReleases releases, FiloRelease release, CancellationToken cancel)
    {
        var data = await releases.AssetAsync(release, "checksums-linux.txt", "filo-linux-" + Cpu, cancel).ConfigureAwait(false);
        return await InspectPayloadAsync(data, cancel).ConfigureAwait(false);
    }

    internal static async Task<FiloPayload> InspectPayloadAsync(byte[] data, CancellationToken cancel)
    {
        using var result = await CommandAsync(data, ["identity"], cancel).ConfigureAwait(false);
        var info = result.RootElement;
        var revision = Text(info, "revision");
        if (Text(info, "product") != "Filo" || info.GetProperty("schema").GetInt32() != 1 ||
            info.GetProperty("management").GetInt32() != 1 || info.GetProperty("modified").GetBoolean() ||
            !FiloPackage.IsRevision(revision))
            throw new InvalidDataException("Unrecognized Filo version.");
        var history = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in info.GetProperty("ancestors").EnumerateArray())
        {
            var value = item.GetString();
            if (history.Count == 256 || value == revision || !FiloPackage.IsRevision(value) || !history.Add(value!))
                throw new InvalidDataException("Invalid Filo ancestry.");
        }
        return new(data, revision, history);
    }

    internal override async Task<string[]> DiscoverAsync(FiloPayload payload, CancellationToken cancel)
    {
        using var reply = await CommandAsync(payload.Content, ["list-clients"], cancel).ConfigureAwait(false);
        // This code is running inside Agora Desktop, including portable and custom-path installs.
        return FiloClients.Canonical(Clients(reply.RootElement, "detected").Append("agora-desktop"));
    }

    private static string[] Expected(FiloStatus status) => [
        "--expected", status.Installed ? status.Revision : "absent",
        "--expected-clients", status.Clients.Count > 0 ? string.Join(',', status.Clients) : "none"
    ];

    internal override async Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel)
    {
        var program = await InstalledAsync(expected.Revision, cancel).ConfigureAwait(false);
        using var result = await CommandAsync(program.Content, ["pair", .. Expected(expected)], cancel).ConfigureAwait(false);
        var info = result.RootElement;
        return new(Text(info, "bind"), info.GetProperty("port").GetInt32(), Text(info, "token"));
    }

    internal override async Task ApplyAsync(FiloPlan plan, string[] selection)
    {
        var program = plan.Payload ?? await InstalledAsync(plan.Before.Revision, CancellationToken.None).ConfigureAwait(false);
        string[] args = plan.Action switch
        {
            FiloAction.Install or FiloAction.Configure => ["install", "--clients", string.Join(',', selection)],
            FiloAction.Upgrade => ["upgrade"],
            FiloAction.Uninstall => ["uninstall", "--keep-settings"],
            FiloAction.Start => ["start"],
            FiloAction.Stop => ["stop"],
            FiloAction.Restart => ["restart"],
            _ => throw new InvalidOperationException()
        };
        using var result = await CommandAsync(program.Content, [.. args, .. Expected(plan.Before)],
            CancellationToken.None, mutation: true).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> CommandAsync(byte[] binary, string[] args, CancellationToken cancel, bool mutation = false)
    {
        if (binary.Length is < 64 or > FiloPackage.MaxArchive || !binary.AsSpan(0, 4).SequenceEqual("\u007fELF"u8) ||
            binary[4] != 2 || binary[5] != 1 || BitConverter.ToUInt16(binary, 18) != (Cpu == "arm64" ? 183 : 62))
            throw new InvalidDataException("Invalid Filo Linux executable.");
        if (string.IsNullOrEmpty(Data) || !Path.IsPathFullyQualified(Data)) throw new InvalidOperationException();
        // /tmp is often noexec. Stage the verified bytes under the same XDG data volume
        // as the managed executable, even if that binary is about to be replaced.
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        string dir = Path.Combine(Data, ".agora-filo-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "filo");
        Directory.CreateDirectory(dir, owner);
        try
        {
            await using (var file = new FileStream(path, new FileStreamOptions
            {
                UnixCreateMode = owner, Access = FileAccess.Write, Mode = FileMode.CreateNew, Options = FileOptions.Asynchronous
            })) await file.WriteAsync(binary, cancel).ConfigureAwait(false);
            var start = new ProcessStartInfo(path)
            {
                WorkingDirectory = dir, UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.ArgumentList.Add("--json");
            cancel.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException();
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(mutation ? 6 : 1));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await error.ConfigureAwait(false);
                var data = await output.ConfigureAwait(false);
                if (process.ExitCode != 0 || data.Length > 65536) throw new InvalidOperationException("Filo operation failed.");
                return JsonDocument.Parse(data);
            }
            catch (OperationCanceledException) when (!mutation)
            {
                if (!process.HasExited) process.Kill();
                throw;
            }
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(dir);
        }
    }
}
