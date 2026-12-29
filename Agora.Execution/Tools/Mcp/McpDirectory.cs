using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class McpRegistry
{
    private readonly Dictionary<string, McpServerConfiguration> published = new(StringComparer.Ordinal);
    internal sealed record Descriptor(string ServerId, string ServerName, McpRemoteTool Remote, AgentTool Tool);
    internal sealed record Server(string Id, string Name, string Status, Descriptor[] Tools)
    {
        internal McpServerEntry? Source { get; init; }
    }

    // Caller holds the settings lock. Never reconnect, refresh or dispatch while reading this snapshot.
    internal Server[] Snapshot(IEnumerable<McpServerConfiguration> configurations)
    {
        lock (gate)
        {
            return configurations.Where(c => c.Enabled).OrderBy(c => c.Id, StringComparer.Ordinal).Select(c =>
            {
                var status = published.TryGetValue(c.Id, out var config) && config.SameAs(c)
                    ? snapshots[c.Id].Status : "idle";
                var name = string.IsNullOrWhiteSpace(c.Name) ? "MCP server" : c.Name;
                if (status != "connected" || !entries.TryGetValue(c.Id, out var entry) || !entry.Configuration.SameAs(c))
                    return new Server(c.Id, name, status == "connected" ? "idle" : status, []);
                var enabled = entry.Remote.Where(t => !c.DisabledTools.Contains(t.Name));
                return new Server(c.Id, name, status, enabled.Zip(entry.Tools, (remote, tool) =>
                    new Descriptor(c.Id, name, remote, tool)).ToArray());
            }).ToArray();
        }
    }
}

internal static class McpDirectory
{
    internal static AgentToolResult List(McpRegistry.Server[] servers, int limit, int offset) =>
        Page("servers", servers, limit, offset,
            "Local state of enabled servers. Listing does not connect or refresh. Availability may change before search or call.",
            s => new { server_id = s.Id, server_name = s.Name, status = s.Status, available_tool_count = s.Tools.Length },
            (_, i) => new { error = "server_entry_too_large", offset = i });

    internal static AgentToolResult Search(McpRegistry.Server[] servers, string query, string? scope, int limit, int offset)
    {
        if (scope != null)
        {
            var server = servers.FirstOrDefault(s => s.Id == scope);
            if (server is null) return new("""{"error":"invalid_server","message":"Use mcp_list_servers for enabled server IDs."}""", true);
            if (server.Status != "connected")
                return new(JsonSerializer.Serialize(new { error = "server_unavailable", status = server.Status }), true);
            servers = [server];
        }
        query = query.Trim();
        var descriptors = servers.SelectMany(s => s.Tools).ToArray();
        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = descriptors.Where(d => d.Tool.Name == query).ToArray();
        if (matches.Length == 0)
            matches = descriptors.Select(d => (descriptor: d, score: Score(d, query, terms)))
                .Where(pair => pair.score >= 0).OrderByDescending(pair => pair.score)
                .ThenBy(pair => pair.descriptor.Tool.Name, StringComparer.Ordinal).Select(pair => pair.descriptor).ToArray();
        return Page("tools", matches, limit, offset,
            "Results reflect currently connected and enabled tools. Tool-specific arguments are validated by the MCP server.",
            d => new { tool_id = d.Tool.Name, server_id = d.ServerId, server_name = d.ServerName,
                name = d.Remote.Name, description = d.Remote.Description, input_schema = d.Remote.InputSchema },
            (d, _) => new { tool_id = d.Tool.Name, error = "schema_too_large" });
    }

    private static int Score(McpRegistry.Descriptor d, string query, string[] terms)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (query.Length == 0) return 0;
        if (query.Equals(d.Tool.Name, comparison)) return 10000;
        if (query.Equals(d.Remote.Name, comparison)) return 5000;
        var parameters = new List<string>();
        Collect(d.Remote.InputSchema, parameters);
        int score = 0;
        foreach (string term in terms)
        {
            if (d.Tool.Name.Contains(term, comparison)) score += 100;
            else if (d.Remote.Name.Contains(term, comparison)) score += 80;
            else if (d.ServerName.Contains(term, comparison)) score += 40;
            else if (parameters.Any(name => name.Contains(term, comparison))) score += 20;
            else if (d.Remote.Description.Contains(term, comparison)) score += 10;
            else return -1;
        }
        return score;
    }

    private static void Collect(JsonElement element, List<string> names)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("properties") && property.Value.ValueKind == JsonValueKind.Object)
                    names.AddRange(property.Value.EnumerateObject().Select(pair => pair.Name));
                Collect(property.Value, names);
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) Collect(child, names);
    }

    private static AgentToolResult Page<T>(string field, T[] all, int limit, int offset, string warning,
        Func<T, object> entry, Func<T, int, object> tooLarge)
    {
        int index = Math.Min(offset, all.Length);
        var items = new JsonArray();
        var page = new JsonObject { [field] = items, ["total"] = all.Length, ["warning"] = warning };
        string Envelope(int next)
        {
            page["returned"] = items.Count;
            page["next_offset"] = next < all.Length ? next : null;
            return page.ToJsonString();
        }
        while (items.Count < limit && index < all.Length)
        {
            items.Add(JsonSerializer.SerializeToNode(entry(all[index])));
            if (Envelope(index + 1).Length > 100_000)
            {
                items.RemoveAt(items.Count - 1);
                if (items.Count > 0) break;
                items.Add(JsonSerializer.SerializeToNode(tooLarge(all[index], index)));
            }
            index++;
        }
        return new(Envelope(index));
    }
}
