using System.Text.Json;

namespace Agora.Execution;

public enum McpTransport { StreamableHttp, ServerSentEvents, Stdio }

public sealed class McpServerConfiguration
{
    public string Id { get; }
    public string Name { get; }
    public Uri? Endpoint { get; }
    public McpTransport Transport { get; }
    public bool Enabled { get; }
    public bool RequiresHeaders { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public IReadOnlySet<string> DisabledTools { get; }
    public string? Command { get; }
    public IReadOnlyList<string> Arguments { get; }
    public string? WorkingDirectory { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }
    public bool RequiresEnvironment { get; }

    public McpServerConfiguration(string id, string name, Uri? endpoint, McpTransport transport = McpTransport.StreamableHttp,
        bool enabled = false, IReadOnlyDictionary<string, string>? headers = null, IEnumerable<string>? disabledTools = null,
        bool requiresHeaders = false, string? command = null, IEnumerable<string>? arguments = null,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, bool requiresEnvironment = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Enum.IsDefined(transport)) throw new ArgumentException("Invalid MCP transport.");
        var args = (arguments ?? []).ToArray();
        var env = new Dictionary<string, string>(environment ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        if (transport == McpTransport.Stdio)
        {
            if (endpoint is not null || string.IsNullOrWhiteSpace(command) || !Path.IsPathFullyQualified(command) || command.Contains('\0') ||
                new[] { ".cmd", ".bat", ".ps1" }.Contains(Path.GetExtension(command), StringComparer.OrdinalIgnoreCase) || args.Length > 256 ||
                args.Any(value => value is null || value.Contains('\0')) || args.Sum(value => (long)value.Length) > 65536 ||
                workingDirectory is not null && (!Path.IsPathFullyQualified(workingDirectory) || workingDirectory.Contains('\0')) ||
                headers?.Count > 0 || requiresHeaders)
                throw new ArgumentException("Stdio MCP requires an absolute executable path, separate arguments and no HTTP headers.");
            if (env.Count > 256 || env.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.IndexOfAny(['=', '\0']) >= 0 ||
                pair.Value is null || pair.Value.Contains('\0')) || env.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > 1048576)
                throw new ArgumentException("Invalid MCP session environment.");
        }
        else if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 || command is not null || args.Length != 0 ||
            workingDirectory is not null || env.Count != 0 || requiresEnvironment)
            throw new ArgumentException("Invalid MCP endpoint or transport configuration.");
        var copy = new Dictionary<string, string>(headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        using var validation = new HttpRequestMessage();
        foreach (var pair in copy)
        {
            if (new[] { "Accept", "Content-Type", "Content-Length", "Host", "Connection", "Cache-Control", "Mcp-Session-Id", "MCP-Protocol-Version" }
                .Contains(pair.Key, StringComparer.OrdinalIgnoreCase) || pair.Value.Any(ch => ch < 32 && ch != '\t' || ch == 127))
                throw new ArgumentException("Invalid or reserved MCP header.");
            validation.Headers.Add(pair.Key, pair.Value);
        }
        if (copy.Count != 0 && endpoint is { Scheme: "http", IsLoopback: false })
            throw new ArgumentException("MCP credentials require HTTPS outside loopback.");
        Id = id; Name = name; Endpoint = endpoint; Transport = transport; Enabled = enabled;
        RequiresHeaders = requiresHeaders || copy.Count != 0;
        Headers = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(copy);
        DisabledTools = System.Collections.Frozen.FrozenSet.ToFrozenSet(disabledTools ?? [], StringComparer.Ordinal);
        Command = command; Arguments = Array.AsReadOnly(args); WorkingDirectory = workingDirectory;
        Environment = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(env);
        RequiresEnvironment = requiresEnvironment || env.Count != 0;
    }

    public McpServerConfiguration WithEnabled(bool enabled) => new(Id, Name, Endpoint, Transport, enabled, Headers, DisabledTools,
        RequiresHeaders, Command, Arguments, WorkingDirectory, Environment, RequiresEnvironment);

    // The catalog owns inactive credentials. A disconnected registry entry
    // can outlive a deleted server and must not keep its session secrets.
    internal McpServerConfiguration Disconnected() =>
        !Enabled && Headers.Count == 0 && Environment.Count == 0 ? this :
            new(Id, Name, Endpoint, Transport, false, null, DisabledTools,
                RequiresHeaders, Command, Arguments, WorkingDirectory, null, RequiresEnvironment);

    internal bool SameAs(McpServerConfiguration other) => Id == other.Id && Name == other.Name && Endpoint == other.Endpoint &&
        Transport == other.Transport && Enabled == other.Enabled && RequiresHeaders == other.RequiresHeaders &&
        DisabledTools.SetEquals(other.DisabledTools) &&
        Headers.Count == other.Headers.Count && Headers.All(pair => other.Headers.TryGetValue(pair.Key, out var value) && value == pair.Value) &&
        Command == other.Command && Arguments.SequenceEqual(other.Arguments) && WorkingDirectory == other.WorkingDirectory &&
        RequiresEnvironment == other.RequiresEnvironment && Environment.Count == other.Environment.Count &&
        Environment.All(pair => other.Environment.TryGetValue(pair.Key, out var value) && value == pair.Value);
}

public sealed record McpRemoteTool(string Name, string Description, JsonElement InputSchema);
public sealed record McpServerSnapshot(string Id, string Name, string Status, int ToolCount, string? Error = null);
