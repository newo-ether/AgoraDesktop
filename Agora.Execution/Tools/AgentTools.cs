using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed record AgentToolResult(string Content, bool IsError = false);

public sealed class AgentTool
{
    public string Name { get; }
    public JsonObjectPayload Definition { get; }
    private readonly Func<JsonElement, CancellationToken, Task<AgentToolResult>> execute;
    public AgentTool(string name, string description, JsonObjectPayload parameters,
        Func<JsonElement, CancellationToken, Task<AgentToolResult>> execute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(parameters);
        Name = name;
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        Definition = new JsonObjectPayload(JsonSerializer.Serialize(new { type = "function", function = new
            { name, description, parameters = parameters.Element } }));
    }
    internal Task<AgentToolResult> ExecuteAsync(JsonElement arguments, CancellationToken token) => execute(arguments, token);
}

public sealed class AgentToolRegistry
{
    private readonly IReadOnlyDictionary<string, AgentTool> tools;
    public AgentToolRegistry(IEnumerable<AgentTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        this.tools = new System.Collections.ObjectModel.ReadOnlyDictionary<string, AgentTool>(
            tools.ToDictionary(t => t.Name, StringComparer.Ordinal));
    }
    internal JsonArray Hosted { get; } = new();
    public IEnumerable<AgentTool> Entries => tools.Values;
    public JsonArray Definitions() => new(tools.Values.Select(t => JsonNode.Parse(t.Definition.Json)).ToArray());
    public async Task<AgentToolResult> ExecuteAsync(ProviderToolCall call, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (call.Name == "agora_malformed_tool_call") return new("The Provider returned a malformed tool call.", true);
        if (!tools.TryGetValue(call.Name, out var tool) &&
            !tools.TryGetValue(BuiltInToolNames.Canonical(call.Name), out tool))
            return new("Tool is unavailable or access is disabled.", true);
        try
        {
            using var arguments = JsonDocument.Parse(call.Arguments);
            if (arguments.RootElement.ValueKind != JsonValueKind.Object) return new("Tool arguments must be an object.", true);
            return await tool.ExecuteAsync(arguments.RootElement.Clone(), token).ConfigureAwait(false)
                ?? new AgentToolResult("Tool returned no result.", true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return new("Tool failed: " + error.GetType().Name, true); }
    }
}
