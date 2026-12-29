using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Renci.SshNet;

namespace Agora.Execution;

public sealed record SshServerConfiguration(string Id, string Name, string Host, int Port, string Username,
    string HostKey, bool Enabled = false, string Description = "");

public sealed partial class DesktopRuntime
{
    private readonly Dictionary<string, SshSession> sshServers = new(StringComparer.Ordinal);
    public IReadOnlyList<SshServerConfiguration> SshConfigurations
    {
        get { lock (conchGate) return sshServers.Values.Select(s => s.Settings).OrderBy(s => s.Name).ToArray(); }
    }

    string? IShellDevices.SshPasswordForEdit(SshServerConfiguration expected)
    {
        lock (conchGate)
            return sshServers.TryGetValue(expected.Id, out var session) && session.Settings == expected
                ? session.PasswordForEdit : null;
    }

    public bool HasSshSession(string id)
    {
        lock (conchGate) return sshServers.TryGetValue(id, out var value) && value.Configured;
    }

    public bool UsesSshPrivateKey(string id)
    {
        lock (conchGate) return sshServers.TryGetValue(id, out var value) && value.UsesPrivateKey;
    }

    private void InitializeSshSettings()
    {
        if (!Settings.Read().Element.TryGetProperty("sshServers", out var list)) return;
        foreach (var row in list.EnumerateArray())
        {
            var server = row.Deserialize<SshServerConfiguration>(JsonSerializerOptions.Web)!;
            ValidateSsh(server);
            var secret = ShellRecords.Read(row, ShellCredentials.For(server));
            sshServers.Add(server.Id, new SshSession(server, secret?.Password, secret?.PrivateKey, secret?.Passphrase));
        }
    }

    private static void ValidateSsh(SshServerConfiguration server)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Username);
        if (server.Name.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase) ||
            server.Port is < 1 or > 65535 || Uri.CheckHostName(server.Host) == UriHostNameType.Unknown)
            throw new ArgumentException("Invalid SSH server name, host or port.");
        if (!string.IsNullOrWhiteSpace(server.HostKey) && !server.HostKey.StartsWith("SHA256:", StringComparison.Ordinal))
            throw new ArgumentException("Enter the host key fingerprint in SHA256:… format.");
    }

    public void SaveSsh(SshServerConfiguration server, string? password = null, string? privateKey = null, string? passphrase = null,
        bool replaceProtocol = false)
    {
        ValidateSsh(server);
        lock (conchGate)
        {
            if (replaceProtocol && (!conchServers.ContainsKey(server.Id) || sshServers.ContainsKey(server.Id)))
                throw new InvalidOperationException("Device changed during editing.");
            if (conchServers.Values.Any(t => (!replaceProtocol || t.Configuration.Id != server.Id) && t.Configuration.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)) ||
                sshServers.Values.Any(t => t.Settings.Id != server.Id && t.Settings.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Shell server names must be unique.");
            var session = new SshSession(server, password, privateKey, passphrase);
            var old = sshServers.GetValueOrDefault(server.Id);
            bool reuse = password == null && privateKey == null && old != null &&
                ShellCredentials.For(old.Settings) == ShellCredentials.For(server);
            if (reuse) session = old!.WithSettings(server);
            if (server.Enabled && !session.Configured) throw new ArgumentException("Enter an SSH password or a private key.");
            if (server.Enabled && string.IsNullOrWhiteSpace(server.HostKey))
                throw new ArgumentException("Verify the host fingerprint before enabling SSH.");
            var row = JsonSerializer.SerializeToNode(server, JsonSerializerOptions.Web)!.AsObject();
            ShellRecords.Change("sshServers", server.Id, row,
                reuse || !session.Configured ? null : new ShellCredentials {
                    Binding = ShellCredentials.For(server), Password = session.UsesPrivateKey ? null : password,
                    PrivateKey = session.UsesPrivateKey ? privateKey : null, Passphrase = session.UsesPrivateKey ? passphrase : null },
                reuse, replaceProtocol ? "conchServers" : null);
            if (replaceProtocol) conchServers.Remove(server.Id);
            sshServers[server.Id] = session;
            if (replaceProtocol) conchGate.Removed((false, server.Id));
            conchGate.Saved((true, server.Id));
        }
    }

    SettingsDeletion IShellDevices.PrepareDeletion(SshServerConfiguration expected) =>
        conchGate.PrepareServer((true, expected.Id), Settings, "sshServers", expected.Id,
            () => sshServers.GetValueOrDefault(expected.Id)?.Settings == expected,
            () => { sshServers.Remove(expected.Id); return Task.CompletedTask; }, ShellRecords.Retire);

    public void RemoveSsh(string id)
    {
        lock (conchGate)
        {
            ShellRecords.Change("sshServers", id);
            sshServers.Remove(id);
            conchGate.Removed((true, id));
        }
    }

    // Capture the key at transport negotiation and reject the connection before authentication.
    public static async Task<string> ProbeSshFingerprintAsync(string host, int port, CancellationToken token)
    {
        using var ssh = new SshClient(host, port, "probe", "");
        string? fingerprint = null;
        ssh.HostKeyReceived += (_, e) => { fingerprint = "SHA256:" + e.FingerPrintSHA256; e.CanTrust = false; };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try { await ssh.ConnectAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception) when (fingerprint is not null && !limit.IsCancellationRequested) { return fingerprint; }
        throw new IOException("Could not capture the SSH host key.");
    }
}

// A new session always gets fresh trust, even when credentials were restored.
internal sealed class SshSession(SshServerConfiguration settings, string? password = null,
    string? key = null, string? passphrase = null)
{
    public SshServerConfiguration Settings { get; } = settings;
    public string TrustKey { get; } = Guid.NewGuid().ToString("N");
    public bool UsesPrivateKey => !string.IsNullOrWhiteSpace(key);
    internal string? PasswordForEdit => UsesPrivateKey ? null : password;
    public bool Configured => !string.IsNullOrEmpty(password) || UsesPrivateKey;
    public SshSession WithSettings(SshServerConfiguration next) => new(next, password, key, passphrase);

    private async Task<T> RunAsync<T>(bool files, Func<BaseClient, Task<T>> action, CancellationToken token)
    {
        if (!Configured || string.IsNullOrWhiteSpace(Settings.HostKey)) throw new IOException("SSH session is missing credentials or host fingerprint.");
        using var keyFile = string.IsNullOrWhiteSpace(key) ? null :
            new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(key)), passphrase ?? "");
        using AuthenticationMethod method = keyFile is null
            ? new PasswordAuthenticationMethod(Settings.Username, password!)
            : new PrivateKeyAuthenticationMethod(Settings.Username, keyFile);
        var info = new ConnectionInfo(Settings.Host, Settings.Port, Settings.Username, method) { Timeout = TimeSpan.FromSeconds(20) };
        using BaseClient client = files
            ? new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(60) }
            : new SshClient(info);
        client.HostKeyReceived += (_, e) => e.CanTrust = Settings.HostKey == "SHA256:" + e.FingerPrintSHA256;
        await client.ConnectAsync(token).ConfigureAwait(false);
        using var stop = token.UnsafeRegister(_ => client.Disconnect(), null);
        return await action(client).ConfigureAwait(false);
    }

    public Task<AgentToolResult> FileAsync(string name, JsonObject data, CancellationToken token) =>
        RunAsync(true, client => Task.Run(() => new ShellFiles((SftpClient)client).Execute(name, data, token), token), token);

    public async Task<AgentToolResult> ExecuteAsync(JsonObject data, CancellationToken token)
    {
        if (data["background"]?.GetValue<bool>() == true) return new("SSH does not support durable background jobs.", true);
        string command = data["command"]!.GetValue<string>();
        string dir = data["workdir"]?.GetValue<string>() ?? "";
        if (dir.Length != 0 && !dir.StartsWith('/')) throw new ArgumentException("SSH working directory must be absolute.");
        string script = dir.Length == 0 ? command : "cd '" + dir.Replace("'", "'\\''") + "' || exit 1\n" + command;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(data["timeout_ms"]!.GetValue<int>());
        try
        {
            return await RunAsync(false, async client =>
            {
                using var job = ((SshClient)client).CreateCommand(script);
                var running = job.ExecuteAsync(limit.Token);
                var stdout = DrainAsync(job.OutputStream, limit.Token);
                var stderr = DrainAsync(job.ExtendedOutputStream, limit.Token);
                await Task.WhenAll(running, stdout, stderr).ConfigureAwait(false);
                var output = await stdout;
                var errors = await stderr;
                var bytes = output.Concat(errors.Length == 0 ? [] : new byte[] { 10 }).Concat(errors).Take(1048577).ToArray();
                return new AgentToolResult(JsonSerializer.Serialize(new { type = "shell_exec", server = Settings.Name, command,
                    exit_code = job.ExitStatus, output = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 1048576)),
                    truncated = bytes.Length > 1048576 }));
            }, limit.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested && limit.IsCancellationRequested)
        { return new("SSH command timed out. Its remote outcome is unknown.", true); }
    }

    private static async Task<byte[]> DrainAsync(Stream stream, CancellationToken token)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is int count && count > 0)
            output.Write(buffer, 0, Math.Min(count, 1048577 - (int)output.Length));
        return output.ToArray();
    }
}
