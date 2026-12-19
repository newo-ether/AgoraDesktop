using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;
using Agora.Runtime;

namespace Agora.Execution;

public sealed record ToolImage(byte[] Bytes, string MimeType, string FileName, bool PreviewOnly = false);
public sealed record AgentToolResult(string Content, bool IsError = false, IReadOnlyList<ToolImage>? Images = null)
{
    internal ShellAcknowledgement? ShellReceipt { get; init; }
    internal string? ToolDisplayName { get; init; }
    internal string? ToolTarget { get; init; }
}

internal delegate Task ToolProgress(string? text, int? percent = null, string? target = null);

public sealed class AgentTool
{
    public string Name { get; }
    public JsonObjectPayload Definition { get; }
    private readonly Func<JsonElement, RunEffectIdentity?, CancellationToken, ToolProgress?, Task<AgentToolResult>> execute;
    public AgentTool(string name, string description, JsonObjectPayload parameters,
        Func<JsonElement, CancellationToken, Task<AgentToolResult>> execute)
        : this(name, description, parameters, (args, _, token) => execute(args, token))
    {
        ArgumentNullException.ThrowIfNull(execute);
    }

    internal AgentTool(string name, string description, JsonObjectPayload parameters,
        Func<JsonElement, RunEffectIdentity?, CancellationToken, Task<AgentToolResult>> execute)
        : this(name, description, parameters, (args, owner, token, _) => execute(args, owner, token))
    {
        ArgumentNullException.ThrowIfNull(execute);
    }

    internal AgentTool(string name, string description, JsonObjectPayload parameters,
        Func<JsonElement, RunEffectIdentity?, CancellationToken, ToolProgress?, Task<AgentToolResult>> execute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(parameters);
        Name = name;
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        Definition = new JsonObjectPayload(JsonSerializer.Serialize(new { type = "function", function = new
            { name, description, parameters = parameters.Element } }));
    }
    internal Task<AgentToolResult> ExecuteAsync(JsonElement arguments, CancellationToken token, RunEffectIdentity? owner = null,
        ToolProgress? progress = null) => execute(arguments, owner, token, progress);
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
    public Task<AgentToolResult> ExecuteAsync(ProviderToolCall call, CancellationToken token) => ExecuteAsync(call, token, null);
    internal async Task<AgentToolResult> ExecuteAsync(ProviderToolCall call, CancellationToken token, RunEffectIdentity? owner,
        ToolProgress? progress = null)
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
            return await tool.ExecuteAsync(arguments.RootElement.Clone(), token, owner, progress).ConfigureAwait(false)
                ?? new AgentToolResult("Tool returned no result.", true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return new("Tool failed: " + error.GetType().Name, true); }
    }
}
