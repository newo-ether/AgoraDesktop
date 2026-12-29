using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private readonly SettingsRevisionGate<string> mcpSettingsGate = new();
    private readonly Dictionary<string, McpServerConfiguration> mcpConfigurations = new(StringComparer.Ordinal);
    public IReadOnlyList<McpServerConfiguration> McpConfigurations
    { get { lock (mcpSettingsGate) return mcpConfigurations.Values.OrderBy(value => value.Name).ToArray(); } }

    public bool McpToolsEnabled => ReadSwitch("mcpToolsEnabled", false);

    public Task SetMcpToolsEnabledAsync(bool enabled)
    {
        lock (mcpSettingsGate)
        {
            Settings.Update(root => root["mcpToolsEnabled"] = enabled);
            return RefreshMcpAsync();
        }
    }

    private void InitializeMcpSettings()
    {
        var root = Settings.Read().Element;
        if (!root.TryGetProperty("mcpServers", out var servers)) return;
        foreach (var server in servers.EnumerateArray())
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
            if (!mcpConfigurations.TryAdd(configuration.Id, configuration)) throw new InvalidDataException("Duplicate MCP server identity.");
        }
    }

    public Task SaveMcpAsync(McpServerConfiguration configuration, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (configuration.Enabled && configuration.RequiresHeaders && configuration.Headers.Count == 0)
            throw new ArgumentException("Session headers are required before enabling this MCP server.");
        if (configuration.Enabled && configuration.RequiresEnvironment && configuration.Environment.Count == 0)
            throw new ArgumentException("Session environment is required before enabling this MCP server.");
        lock (mcpSettingsGate)
        {
            var updated = new Dictionary<string, McpServerConfiguration>(mcpConfigurations, StringComparer.Ordinal) { [configuration.Id] = configuration };
            PersistMcp(updated.Values, configuration.Enabled);
            mcpConfigurations[configuration.Id] = configuration;
            mcpSettingsGate.Saved(configuration.Id);
            // Legacy callers explicitly enabling a server predate the global switch.
            return Mcp.ConfigureAsync(McpToolsEnabled ? configuration : configuration.WithEnabled(false), token);
        }
    }

    SettingsDeletion IMcpSettings.PrepareDeletion(McpServerConfiguration expected) =>
        mcpSettingsGate.PrepareServer(expected.Id, Settings, "mcpServers", expected.Id,
            () => mcpConfigurations.GetValueOrDefault(expected.Id) == expected,
            () =>
            {
                mcpConfigurations.Remove(expected.Id);
                return Mcp.ConfigureAsync(expected.WithEnabled(false));
            });

    public Task RemoveMcpAsync(string id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (mcpSettingsGate)
        {
            if (!mcpConfigurations.TryGetValue(id, out var removed)) return Task.CompletedTask;
            PersistMcp(mcpConfigurations.Values.Where(value => value.Id != id));
            mcpConfigurations.Remove(id);
            mcpSettingsGate.Removed(id);
            return Mcp.ConfigureAsync(removed.WithEnabled(false), token);
        }
    }

    public Task RefreshMcpServerAsync(string id, CancellationToken token = default)
    {
        lock (mcpSettingsGate)
        {
            if (!McpToolsEnabled || !mcpConfigurations.TryGetValue(id, out var current) || !current.Enabled)
                return Task.CompletedTask;
            return Mcp.ConfigureAsync(current, token);
        }
    }

    public Task RefreshMcpAsync(CancellationToken token = default)
    {
        lock (mcpSettingsGate)
        {
            bool enabled = McpToolsEnabled;
            return Task.WhenAll(mcpConfigurations.Values
                .Select(value => enabled ? value : value.WithEnabled(false))
                .Where(value => !value.Enabled || (!value.RequiresHeaders || value.Headers.Count != 0) &&
                    (!value.RequiresEnvironment || value.Environment.Count != 0))
                .Select(value => Mcp.ConfigureAsync(value, token)));
        }
    }

    private void PersistMcp(IEnumerable<McpServerConfiguration> values, bool enabling = false) => Settings.Update(root =>
    {
        if (enabling && !root.ContainsKey("mcpToolsEnabled")) root["mcpToolsEnabled"] = true;
        root["mcpServers"] = new JsonArray(values.Select(value => (JsonNode)new JsonObject
        {
            ["id"] = value.Id, ["name"] = value.Name, ["endpoint"] = value.Endpoint?.ToString(), ["transport"] = value.Transport.ToString(),
            ["enabled"] = value.Enabled, ["requiresHeaders"] = value.RequiresHeaders,
            ["command"] = value.Command, ["workingDirectory"] = value.WorkingDirectory,
            ["arguments"] = new JsonArray(value.Arguments.Select(argument => (JsonNode?)JsonValue.Create(argument)).ToArray()),
            ["requiresEnvironment"] = value.RequiresEnvironment,
            ["disabledTools"] = new JsonArray(value.DisabledTools.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray())
        }).ToArray());
    });
}
