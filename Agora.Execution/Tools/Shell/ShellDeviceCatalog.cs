using Renci.SshNet;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// A list item identifies one publication, including credentials that do not
// appear in its display data. A new save creates a different item even if the
// address, display name and id all stay the same.
public sealed class ShellDeviceEntry
{
    public ConchServerConfiguration? Conch { get; }
    public SshServerConfiguration? Ssh { get; }
    public bool Configured { get; }
    public bool UsesPrivateKey { get; }
    public string Id => Conch?.Id ?? Ssh!.Id;
    public string Name => Conch?.Name ?? Ssh!.Name;
    public string Description => Conch?.Description ?? Ssh!.Description;
    public bool Enabled => (Conch?.Enabled ?? Ssh!.Enabled) && Configured;

    internal ShellDeviceEntry(ConchServerConfiguration server, bool configured) =>
        (Conch, Configured) = (server, configured);

    internal ShellDeviceEntry(SshSession session) =>
        (Ssh, Configured, UsesPrivateKey) = (session.Settings,
            session.Configured && !string.IsNullOrWhiteSpace(session.Settings.HostKey), session.UsesPrivateKey);
}

public sealed class ShellDeviceEdit
{
    private readonly ShellDeviceCatalog catalog;
    public ShellDeviceEntry? Source { get; }
    public string Id { get; }

    internal ShellDeviceEdit(ShellDeviceCatalog catalog, ShellDeviceEntry? source)
    {
        this.catalog = catalog;
        Source = source;
        Id = source?.Id ?? Guid.NewGuid().ToString("N");
    }

    public string? ReadCredential() => Source == null ? null : catalog.ReadCredential(Source);
    public void CheckCurrent()
    {
        if (Source != null) catalog.CheckCurrent(Source);
    }
    public bool NameAvailable(string name) => catalog.NameAvailable(name, Source);
    public void SaveConch(ConchServerConfiguration server, string? key) =>
        catalog.SaveConch(server, key, Source?.Ssh != null, this);
    public void SaveSsh(SshServerConfiguration server, string? password, string? privateKey, string? passphrase) =>
        catalog.SaveSsh(server, password, privateKey, passphrase, Source?.Conch != null, this);
}

public sealed class ShellDeviceCatalog
{
    // Capture the key at transport negotiation and reject the connection before authentication.
    internal static async Task<string> ProbeSshFingerprintAsync(string host, int port, CancellationToken token)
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

    private sealed class Device(ShellDeviceEntry entry, ServerRecord record, ConchClient? client = null, SshSession? session = null)
    {
        public ShellDeviceEntry Entry => entry;
        public ServerRecord Record => record;
        public ConchClient? Client => client;
        public SshSession? Session => session;
    }
    private const string Conch = "conchServers", Ssh = "sshServers";
    private readonly Dictionary<(bool Ssh, string Id), Device> devices = [];
    private readonly object gate = new();
    private readonly DesktopSettingsStore settings;
    private readonly ShellCredentialStore records;
    private readonly HttpClient http;
    private bool closed;
    public SettingToggle Tools => settings.ShellTools;
    public SettingToggle Confirmation => settings.ShellConfirmation;
    public SettingToggle Local => settings.LocalShell;

    internal ShellDeviceCatalog(DesktopSettingsStore settings, ShellCredentialStore records, HttpClient http)
    {
        this.settings = settings;
        this.records = records;
        this.http = http;
        var root = settings.Read().Element;
        if (root.TryGetProperty(Ssh, out var list))
            foreach (var row in list.EnumerateArray())
            {
                var server = row.Deserialize<SshServerConfiguration>(JsonSerializerOptions.Web)!;
                ValidateSsh(server);
                var secret = records.Read(row, ShellCredentials.For(server));
                var session = new SshSession(server, secret?.Password, secret?.PrivateKey, secret?.Passphrase);
                devices.Add((true, server.Id), new(new(session), new(Ssh, server.Id, row), session: session));
            }
        if (!root.TryGetProperty(Conch, out var values)) return;
        foreach (var row in values.EnumerateArray())
        {
            var server = new ConchServerConfiguration(row.GetProperty("id").GetString()!, row.GetProperty("name").GetString()!,
                new Uri(row.GetProperty("endpoint").GetString()!, UriKind.Absolute), row.GetProperty("enabled").GetBoolean(),
                row.TryGetProperty("description", out var description) ? description.GetString() ?? "" : "");
            ValidateConch(server);
            var credential = records.Read(row, ShellCredentials.For(server));
            var key = credential?.ApiKey;
            server = server with { Tunnel = credential?.Tunnel };
            var client = string.IsNullOrWhiteSpace(key) ? null : ConchClient.For(http, server, key);
            if (!devices.TryAdd((false, server.Id), new(new(server, client != null), new(Conch, server.Id, row), client)))
                throw new InvalidDataException("Duplicate Conch identity.");
        }
    }

    public IReadOnlyList<ShellDeviceEntry> Read()
    {
        lock (gate) return devices.Values.Select(device => device.Entry).OrderBy(row => row.Ssh != null)
            .ThenBy(row => row.Name).ToArray();
    }

    internal void Close()
    {
        lock (gate)
        {
            closed = true;
            devices.Clear();
        }
    }

    public bool Current(ShellDeviceEntry entry)
    {
        lock (gate) return devices.GetValueOrDefault((entry.Ssh != null, entry.Id))?.Entry == entry;
    }

    internal bool NameAvailable(string name, ShellDeviceEntry? source)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase)) return false;
        lock (gate) return devices.Values.All(item =>
            source != null && item.Entry.Id == source.Id && (item.Entry.Ssh == null) == (source.Ssh == null) ||
            !item.Entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public ShellDeviceEdit BeginEdit(ShellDeviceEntry? entry)
    {
        lock (gate)
        {
            Require(!closed && (entry == null || Current(entry)));
            return new(this, entry);
        }
    }

    internal void CheckCurrent(ShellDeviceEntry entry)
    {
        lock (gate)
        {
            Require(Current(entry));
            var device = devices[(entry.Ssh != null, entry.Id)];
            Require(device.Record.Current(JsonNode.Parse(settings.Read().Json)!.AsObject()));
        }
    }

    internal string? ReadCredential(ShellDeviceEntry entry)
    {
        lock (gate)
        {
            CheckCurrent(entry);
            var device = devices[(entry.Ssh != null, entry.Id)];
            return device.Client?.KeyForEdit ?? device.Session?.PasswordForEdit;
        }
    }

    public ShellDeviceEntry SetEnabled(ShellDeviceEntry entry, bool enabled)
    {
        lock (gate)
        {
            var edit = BeginEdit(entry);
            if (entry.Ssh is { } ssh) edit.SaveSsh(ssh with { Enabled = enabled }, null, null, null);
            else edit.SaveConch(entry.Conch! with { Enabled = enabled }, null);
            return devices[(entry.Ssh != null, entry.Id)].Entry;
        }
    }

    public SettingsDeletion PrepareDeletion(ShellDeviceEntry entry) => new(() =>
    {
        lock (gate)
        {
            SettingsDeletion.Require(Current(entry));
            Remove(entry.Ssh != null, entry.Id);
            return Task.CompletedTask;
        }
    });

    internal void Remove(bool ssh, string id)
    {
        lock (gate)
        {
            if (!devices.TryGetValue((ssh, id), out var device)) return;
            records.Change(device.Record, ssh ? Ssh : Conch);
            devices.Remove((ssh, id));
        }
    }

    private static void Require(bool current)
    {
        if (!current) throw new InvalidOperationException("Device changed during editing.");
    }

    private Device? Previous(bool ssh, string id, string name, bool replace, ShellDeviceEdit? edit)
    {
        Require(!closed);
        var source = devices.GetValueOrDefault((replace ? !ssh : ssh, id));
        if (edit != null) Require(edit.Id == id && source?.Entry == edit.Source &&
            (edit.Source != null || !devices.ContainsKey((!ssh, id))));
        if (replace) Require(source != null && !devices.ContainsKey((ssh, id)));
        if (!NameAvailable(name, source?.Entry))
            throw new ArgumentException(ssh ? "Shell server names must be unique." : "Conch server names must be unique.");
        return source;
    }

    internal void SaveConch(ConchServerConfiguration server, string? sessionKey, bool replace, ShellDeviceEdit? edit = null)
    {
        ValidateConch(server);
        lock (gate)
        {
            var source = Previous(false, server.Id, server.Name, replace, edit);
            bool reuse = sessionKey == null && source?.Entry.Conch?.Endpoint == server.Endpoint;
            var client = reuse ? source!.Client : string.IsNullOrEmpty(sessionKey) ? null :
                ConchClient.For(http, server, sessionKey);
            if (server.Enabled && client == null) throw new ArgumentException("An API key is required to enable Conch.");
            var row = JsonSerializer.SerializeToNode(server, JsonSerializerOptions.Web)!.AsObject();
            records.Change(source?.Record ?? new(Conch, server.Id), Conch, row,
                string.IsNullOrEmpty(sessionKey) ? null : new ShellCredentials {
                    Binding = ShellCredentials.For(server), ApiKey = sessionKey, Tunnel = server.Tunnel }, reuse);
            if (replace) devices.Remove((true, server.Id));
            devices[(false, server.Id)] = new(new(server, client != null), new(Conch, server.Id, row), client);
        }
    }

    internal void SaveSsh(SshServerConfiguration server, string? password, string? privateKey, string? passphrase,
        bool replace, ShellDeviceEdit? edit = null)
    {
        ValidateSsh(server);
        lock (gate)
        {
            var source = Previous(true, server.Id, server.Name, replace, edit);
            var old = source?.Session;
            bool reuse = password == null && privateKey == null && old != null &&
                ShellCredentials.For(old.Settings) == ShellCredentials.For(server);
            var session = reuse ? old!.WithSettings(server) : new SshSession(server, password, privateKey, passphrase);
            if (server.Enabled && !session.Configured) throw new ArgumentException("Enter an SSH password or a private key.");
            if (server.Enabled && string.IsNullOrWhiteSpace(server.HostKey))
                throw new ArgumentException("Verify the host fingerprint before enabling SSH.");
            var row = JsonSerializer.SerializeToNode(server, JsonSerializerOptions.Web)!.AsObject();
            records.Change(source?.Record ?? new(Ssh, server.Id), Ssh, row,
                reuse || !session.Configured ? null : new ShellCredentials {
                    Binding = ShellCredentials.For(server), Password = session.UsesPrivateKey ? null : password,
                    PrivateKey = session.UsesPrivateKey ? privateKey : null, Passphrase = session.UsesPrivateKey ? passphrase : null },
                reuse);
            if (replace) devices.Remove((false, server.Id));
            devices[(true, server.Id)] = new(new(session), new(Ssh, server.Id, row), session: session);
        }
    }

    internal bool HasSshSession(string id)
    {
        lock (gate) return devices.GetValueOrDefault((true, id))?.Session?.Configured == true;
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

    private static void ValidateConch(ConchServerConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Id); ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Name);
        if (configuration.Name.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase) || !configuration.Endpoint.IsAbsoluteUri || configuration.Endpoint.AbsolutePath != "/" ||
            configuration.Endpoint.Scheme is not ("http" or "https") || configuration.Endpoint.UserInfo.Length != 0 ||
            configuration.Endpoint.Query.Length != 0 || configuration.Endpoint.Fragment.Length != 0) throw new ArgumentException("Invalid Conch server.");
    }

    internal sealed record Target(string Name, string Description, ConchServerConfiguration? Server = null,
        ConchClient? Client = null, SshSession? Ssh = null)
    {
        public string TrustKey => Ssh?.TrustKey ?? Client?.TrustKey ?? LocalShellTools.ServerName;
        public object Describe() => Ssh is not null
            ? new { name = Name, description = Description, type = "ssh", host = Ssh.Settings.Host, port = Ssh.Settings.Port }
            : Server is not null
                ? new { name = Name, description = Description, type = "conch", url = Server.Endpoint }
                : new { name = Name, description = Description, type = "local" };
    }

    internal Target[] Targets(bool local)
    {
        var targets = new List<Target>();
        if (local) targets.Add(new(LocalShellTools.ServerName, $"{ExecutionPlatform.Current.ShellName} as the current user"));
        lock (gate)
        {
            foreach (var device in devices.Values)
                if (device.Entry is { Enabled: true, Conch: { } server })
                    targets.Add(new(server.Name, server.Description, server, device.Client));
            foreach (var device in devices.Values)
                if (device.Entry is { Enabled: true, Ssh: { } server })
                    targets.Add(new(server.Name, server.Description, Ssh: device.Session));
        }
        return targets.ToArray();
    }
}
