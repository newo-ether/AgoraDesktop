using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// The list never receives server headers or environment variables. Each edit
// and reconnect is bound to a particular publication, even for identical IDs.
public sealed class McpServerEntry
{
    public string Id { get; }
    public string Name { get; }
    public McpTransport Transport { get; }
    public bool Enabled { get; }
    public bool MissingCredentials { get; }

    internal McpServerEntry(McpServerConfiguration server)
    {
        Id = server.Id;
        Name = string.IsNullOrWhiteSpace(server.Name) ? server.Endpoint?.ToString() ?? "" : server.Name;
        Transport = server.Transport;
        Enabled = server.Enabled;
        MissingCredentials = server.RequiresHeaders && server.Headers.Count == 0 ||
            server.RequiresEnvironment && server.Environment.Count == 0;
    }
}

public sealed class McpServerCatalog
{
    private const string Section = "mcpServers";
    private readonly object gate = new();
    private readonly DesktopSettingsStore settings;
    private readonly McpRegistry registry;
    private sealed class Server(McpServerConfiguration configuration, ServerRecord record)
    {
        internal McpServerEntry Entry { get; } = new(configuration);
        internal McpServerConfiguration Configuration => configuration;
        internal ServerRecord Record => record;
    }
    private readonly Dictionary<string, Server> servers = new(StringComparer.Ordinal);
    private bool closed;

    internal McpServerCatalog(DesktopSettingsStore settings, McpRegistry registry)
    {
        this.settings = settings;
        this.registry = registry;
        var root = settings.Read().Element;
        if (!root.TryGetProperty("mcpServers", out var stored)) return;
        foreach (var server in stored.EnumerateArray())
        {
            var value = server;
            string? Text(string name) => value.TryGetProperty(name, out var item) && item.ValueKind == System.Text.Json.JsonValueKind.String ? item.GetString() : null;
            var configuration = new McpServerConfiguration(value.GetProperty("id").GetString()!, value.GetProperty("name").GetString()!,
                Text("endpoint") is { } endpoint ? new Uri(endpoint, UriKind.Absolute) : null,
                Enum.Parse<McpTransport>(value.GetProperty("transport").GetString()!), value.GetProperty("enabled").GetBoolean(),
                disabledTools: value.GetProperty("disabledTools").EnumerateArray().Select(item => item.GetString()!),
                requiresHeaders: value.GetProperty("requiresHeaders").GetBoolean(), command: Text("command"),
                arguments: value.TryGetProperty("arguments", out var args) ? args.EnumerateArray().Select(item => item.GetString()!) : [],
                workingDirectory: Text("workingDirectory"), requiresEnvironment: value.TryGetProperty("requiresEnvironment", out var required) && required.GetBoolean());
            var record = new ServerRecord(Section, configuration.Id, value);
            if (!servers.TryAdd(configuration.Id, new(configuration, record)))
                throw new InvalidDataException("Duplicate MCP server identity.");
        }
    }

    public bool Enabled => settings.Read().Element.TryGetProperty("mcpToolsEnabled", out var flag) && flag.GetBoolean();

    public IReadOnlyList<McpServerEntry> Read()
    {
        lock (gate) return servers.Values.Select(item => item.Entry).OrderBy(item => item.Name).ToArray();
    }

    internal IReadOnlyList<McpServerConfiguration> Configurations
    {
        get { lock (gate) return servers.Values.Select(item => item.Configuration).OrderBy(item => item.Name).ToArray(); }
    }

    internal void Close()
    {
        lock (gate)
        {
            closed = true;
            servers.Clear();
        }
    }

    private static void Require(bool current)
    {
        if (!current) throw new InvalidOperationException("Failed to submit. Please try again.");
    }

    private JsonObject Document() => JsonNode.Parse(settings.Read().Json)!.AsObject();

    public bool Current(McpServerEntry entry)
    {
        lock (gate) return servers.GetValueOrDefault(entry.Id)?.Entry == entry;
    }

    public McpServerConfiguration BeginEdit(McpServerEntry entry)
    {
        lock (gate)
        {
            Require(Current(entry));
            var server = servers[entry.Id];
            Require(server.Record.Current(Document()));
            return server.Configuration;
        }
    }

    public Task ChangeEnabledAsync(bool displayed) => SetEnabledAsync(!displayed, displayed);

    internal Task SetEnabledAsync(bool enabled, bool? expected = null)
    {
        McpRegistry.Pending[] pending;
        lock (gate)
        {
            Require(!closed);
            settings.Update(root =>
            {
                if (expected != null) Require((root["mcpToolsEnabled"]?.GetValue<bool>() ?? false) == expected);
                root["mcpToolsEnabled"] = enabled;
            });
            pending = QueueAll();
        }
        return Observe(pending);
    }

    public Task SaveAsync(McpServerEntry? original, McpServerConfiguration next)
    {
        McpRegistry.Pending pending;
        lock (gate)
        {
            Require(original == null ? !servers.ContainsKey(next.Id) : original.Id == next.Id && Current(original));
            pending = Publish(next, fromEditor: true);
        }
        return registry.Observe(pending);
    }

    public (McpServerEntry Entry, Task Completion) SetEnabled(McpServerEntry entry, bool enabled)
    {
        McpRegistry.Pending pending;
        McpServerEntry updated;
        lock (gate)
        {
            Require(Current(entry));
            pending = Publish(servers[entry.Id].Configuration.WithEnabled(enabled), fromEditor: true);
            updated = servers[entry.Id].Entry;
        }
        return (updated, registry.Observe(pending));
    }

    internal Task SaveAsync(McpServerConfiguration configuration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        McpRegistry.Pending pending;
        lock (gate) pending = Publish(configuration);
        return registry.Observe(pending, token);
    }

    private static JsonObject Serialize(McpServerConfiguration value) => new()
    {
        ["id"] = value.Id, ["name"] = value.Name, ["endpoint"] = value.Endpoint?.ToString(), ["transport"] = value.Transport.ToString(),
        ["enabled"] = value.Enabled, ["requiresHeaders"] = value.RequiresHeaders,
        ["command"] = value.Command, ["workingDirectory"] = value.WorkingDirectory,
        ["arguments"] = new JsonArray(value.Arguments.Select(argument => (JsonNode?)JsonValue.Create(argument)).ToArray()),
        ["requiresEnvironment"] = value.RequiresEnvironment,
        ["disabledTools"] = new JsonArray(value.DisabledTools.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray())
    };

    private McpRegistry.Pending Publish(McpServerConfiguration configuration, bool fromEditor = false)
    {
        Require(!closed);
        if (configuration.Enabled && configuration.RequiresHeaders && configuration.Headers.Count == 0)
            throw new ArgumentException("Session headers are required before enabling this MCP server.");
        if (configuration.Enabled && configuration.RequiresEnvironment && configuration.Environment.Count == 0)
            throw new ArgumentException("Session environment is required before enabling this MCP server.");
        var id = configuration.Id;
        var before = servers.GetValueOrDefault(id)?.Record ?? new ServerRecord(Section, id);
        var next = Serialize(configuration);
        settings.Update(root =>
        {
            var row = before.CheckedRow(root, Section, deleting: false);
            // Legacy non-UI callers explicitly enabling a server predate the global switch.
            if (fromEditor) Require(root["mcpToolsEnabled"]?.GetValue<bool>() == true);
            else if (configuration.Enabled && !root.ContainsKey("mcpToolsEnabled")) root["mcpToolsEnabled"] = true;
            before.Replace(root, row, Section, next);
        });
        servers[id] = new(configuration, new(Section, id, next));
        return registry.Queue(Enabled ? configuration : configuration.Disconnected());
    }

    public SettingsDeletion PrepareDeletion(McpServerEntry expected) =>
        new(() => RemoveAsync(expected.Id, default, expected));

    internal Task RemoveAsync(string id, CancellationToken token, McpServerEntry? expected = null)
    {
        token.ThrowIfCancellationRequested();
        McpRegistry.Pending pending;
        lock (gate)
        {
            if (expected != null) SettingsDeletion.Require(Current(expected));
            if (!servers.TryGetValue(id, out var removed)) return Task.CompletedTask;
            settings.Update(root =>
            {
                var row = removed.Record.CheckedRow(root, Section, deleting: expected != null);
                removed.Record.Replace(root, row, Section, null);
            });
            servers.Remove(id);
            pending = registry.Queue(removed.Configuration.Disconnected());
        }
        return registry.Observe(pending, token);
    }

    public Task RefreshAsync(McpServerEntry entry) => RefreshAsync(entry.Id, default, entry);

    internal Task RefreshAsync(string id, CancellationToken token, McpServerEntry? expected = null)
    {
        token.ThrowIfCancellationRequested();
        McpRegistry.Pending pending;
        lock (gate)
        {
            if (expected != null) Require(Current(expected));
            if (!Enabled || !servers.TryGetValue(id, out var server) || !server.Entry.Enabled)
                return Task.CompletedTask;
            Require(server.Record.Current(Document()));
            pending = registry.Queue(server.Configuration);
        }
        return registry.Observe(pending, token);
    }

    public Task RefreshAllAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        McpRegistry.Pending[] pending;
        lock (gate) pending = QueueAll();
        return Observe(pending, token);
    }

    private McpRegistry.Pending[] QueueAll()
    {
        bool enabled = Enabled;
        var document = Document();
        return servers.Values.Select(server =>
        {
            var configuration = server.Configuration;
            return enabled && server.Record.Current(document) && !server.Entry.MissingCredentials
                ? configuration : configuration.Disconnected();
        }).Select(registry.Queue).ToArray();
    }

    private Task Observe(McpRegistry.Pending[] pending, CancellationToken token = default) =>
        Task.WhenAll(pending.Select(work => registry.Observe(work, token)));

    internal McpRegistry.Server[] Snapshot()
    {
        lock (gate)
        {
            if (!Enabled) return [];
            var current = registry.Snapshot(servers.Values.Select(server => server.Configuration));
            return current.Select(item => item with { Source = servers[item.Id].Entry }).ToArray();
        }
    }

    internal Task DiscoverAsync(McpRegistry.Server[] idle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        McpRegistry.Pending[] pending;
        lock (gate)
        {
            if (!Enabled) return Task.CompletedTask;
            var document = Document();
            var current = Snapshot();
            pending = current.Where(server => server.Status == "idle" &&
                    idle.Any(previous => previous.Source == server.Source) && !server.Source!.MissingCredentials)
                .Select(server => servers[server.Id]).Where(server => server.Record.Current(document))
                .Select(server => registry.Queue(server.Configuration)).ToArray();
        }
        return Observe(pending, token);
    }
}
