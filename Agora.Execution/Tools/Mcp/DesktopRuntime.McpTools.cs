using System.Text.Json;
using System.Text;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // Partial JSON is only used to label a streaming segment, never to authorize execution.
    internal static string? StreamingMcpId(string args)
    {
        var utf8 = Encoding.UTF8.GetBytes(args[..Math.Min(args.Length, 4096)]);
        var reader = new Utf8JsonReader(utf8, isFinalBlock: false, state: default);
        string? id = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                bool tool = reader.ValueTextEquals("tool_id");
                bool arguments = reader.ValueTextEquals("arguments");
                if (tool && id != null) return null;
                if (!reader.Read()) break;
                if (arguments && reader.TokenType != JsonTokenType.StartObject) return null;
                if (tool)
                {
                    if (reader.TokenType != JsonTokenType.String) return null;
                    id = reader.GetString();
                }
            }
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        catch (JsonException) { return null; }
    }

    public (string Target, string Name)? McpPresentation(string arguments)
    {
        if (StreamingMcpId(arguments) is not { } id) return null;
        lock (mcpSettingsGate)
        {
            var matches = Mcp.Snapshot(mcpConfigurations.Values).SelectMany(s => s.Tools).Where(t => t.Tool.Name == id).Take(2).ToArray();
            return matches.Length == 1 ? (matches[0].ServerName, matches[0].Remote.Name) : null;
        }
    }

    private IEnumerable<AgentTool> McpDirectoryTools(string conversationId)
    {
        if (!McpToolsEnabled) yield break;
        var configs = McpConfigurations.Where(c => c.Enabled).OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
        var listed = configs.Take(32).Select(c => new
        {
            id = c.Id,
            name = string.IsNullOrWhiteSpace(c.Name) ? "MCP server" : c.Name[..Math.Min(c.Name.Length, 80)]
        });
        var note = configs.Length == 0 ? "" :
            " Enabled MCP servers (configuration only; call mcp_list_servers for live status): " + JsonSerializer.Serialize(listed) +
            (configs.Length > 32 ? $" (+{configs.Length - 32} more; use mcp_list_servers)" : "");
        AgentTool Tool(string name, string description, string schema) =>
            new(name, description, new JsonObjectPayload(schema), (args, token) => DispatchMcpAsync(conversationId, name, args, token));
        yield return Tool("mcp_list_servers",
            "List enabled MCP servers (paginated) with IDs, connection status, and tool counts, including unavailable/empty ones. Does not connect or refresh.",
            """{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":50,"default":20},"offset":{"type":"integer","minimum":0,"default":0}},"required":[],"additionalProperties":false}""");
        yield return Tool("mcp_search_tools",
            "Search tools on user-connected MCP servers before saying an external capability is unavailable. Returns exact tool IDs, descriptions, and input schemas (paginated; keyword match, not semantic)." + note,
            """{"type":"object","properties":{"query":{"type":"string","description":"Empty string to browse, exact tool ID for its schema, or keywords matching tool/server names, descriptions, and parameters."},"server_id":{"type":"string","description":"Optional exact server ID to scope search (errors without widening if invalid or unavailable)."},"limit":{"type":"integer","minimum":1,"maximum":10,"default":5},"offset":{"type":"integer","minimum":0,"default":0}},"required":["query"],"additionalProperties":false}""");
        yield return Tool("mcp_call_tool",
            "Invoke an MCP tool discovered via mcp_search_tools. Availability is rechecked at dispatch; the server validates arguments.",
            """{"type":"object","properties":{"tool_id":{"type":"string","description":"Exact tool_id from mcp_search_tools."},"arguments":{"type":"object","description":"JSON object (not a JSON-encoded string) matching input_schema.","additionalProperties":true}},"required":["tool_id","arguments"],"additionalProperties":false}""");
    }

    private async Task<AgentToolResult> DispatchMcpAsync(string conversationId, string name, JsonElement args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool Only(params string[] allowed)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            return args.EnumerateObject().All(p => allowed.Contains(p.Name) && keys.Add(p.Name));
        }
        string? TextField(string field) => args.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
        int Integer(string field, int fallback) => !args.TryGetProperty(field, out var v) ? fallback :
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -1;
        bool Enabled() => McpToolsEnabled && !DisabledGroups(ChatSettings(conversationId)).Contains("mcp");
        McpRegistry.Server[] servers;
        lock (mcpSettingsGate)
        {
            if (!Enabled()) return new("MCP tools are disabled.", true);
            servers = Mcp.Snapshot(mcpConfigurations.Values);
        }
        int offset = Integer("offset", 0);
        switch (name)
        {
            case "mcp_list_servers":
                var page = Integer("limit", 20);
                if (!Only("limit", "offset") || page is < 1 or > 50 || offset < 0)
                    return new("Invalid list arguments. Use limit 1..50 and offset >= 0.", true);
                return McpDirectory.List(servers, page, offset);
            case "mcp_search_tools":
                var limit = Integer("limit", 5);
                var scope = TextField("server_id");
                if (!Only("query", "server_id", "limit", "offset") || TextField("query") is not { } query ||
                    (scope is null && args.TryGetProperty("server_id", out _)) || limit is < 1 or > 10 || offset < 0)
                    return new("Invalid search arguments. Use a query string, optional server_id, limit 1..10 and offset >= 0.", true);
                // A fresh desktop session defers reconnecting saved, authorized servers until
                // first discovery. Never start a process from an archive, a list or an unknown ID.
                var idle = servers.Where(s => s.Status == "idle" && (scope is null || scope == s.Id)).ToArray();
                if (idle.Length != 0)
                {
                    Task[] pending;
                    lock (mcpSettingsGate)
                    {
                        if (!Enabled()) return new("MCP tools are disabled.", true);
                        var current = Mcp.Snapshot(mcpConfigurations.Values);
                        pending = current.Where(s => s.Status == "idle" && idle.Any(previous => previous.Id == s.Id))
                            .Select(s => mcpConfigurations[s.Id])
                            .Where(c => (!c.RequiresEnvironment || c.Environment.Count != 0) && (!c.RequiresHeaders || c.Headers.Count != 0))
                            .Select(c => Mcp.ConfigureAsync(c, token)).ToArray();
                    }
                    await Task.WhenAll(pending).ConfigureAwait(false);
                    lock (mcpSettingsGate)
                    {
                        if (!Enabled()) return new("MCP tools are disabled.", true);
                        servers = Mcp.Snapshot(mcpConfigurations.Values);
                    }
                }
                return McpDirectory.Search(servers, query, scope, limit, offset);
            case "mcp_call_tool":
                var id = TextField("tool_id");
                if (!Only("tool_id", "arguments") || string.IsNullOrWhiteSpace(id) ||
                    !args.TryGetProperty("arguments", out var inner) || inner.ValueKind != JsonValueKind.Object)
                    return new("mcp_call_tool requires an exact tool_id and an arguments JSON object.", true);
                var matches = servers.SelectMany(server => server.Tools).Where(d => d.Tool.Name == id).Take(2).ToArray();
                if (matches.Length != 1) return new("Unknown, ambiguous, disabled or disconnected MCP tool.", true);
                var selected = matches[0];
                // The bound descriptor rechecks its own session immediately before making the call.
                var result = await selected.Tool.ExecuteAsync(inner, token).ConfigureAwait(false);
                return result with { ToolTarget = selected.ServerName, ToolDisplayName = selected.Remote.Name };
            default:
                return new("Unknown MCP tool.", true);
        }
    }
}
