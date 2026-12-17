using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed class CompactCapacityException(int estimate, int capacity)
    : InvalidOperationException($"The compact request needs approximately {estimate:N0} input tokens. " +
        $"This model has {capacity:N0} available. Select a model with a larger context window.")
{
    public int Estimate { get; } = estimate;
    public int Capacity { get; } = capacity;
}

// A provider-reported input limit is independent of the user's context rollout budget.
// Unknown limits must not be inferred from model names, aliases or unrelated endpoints.
internal sealed record ModelCapacity(int? Input, int? Context)
{
    public static string Source(DesktopProviderInfo provider) =>
        provider.Protocol + ":" + provider.BaseUrl.Trim().TrimEnd('/');

    private static int? Positive(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out int limit) && limit > 0 ? limit : null;

    public static ModelCapacity? FromCatalog(JsonObject model)
    {
        int? input = Positive(model["inputTokenLimit"]) ?? Positive(model["max_input_tokens"]);
        int? context = Positive(model["context_length"]) ?? Positive(model["context_window"]);
        return input == null && context == null ? null : new(input, context);
    }

    public static int? AvailableInput(JsonObject root, DesktopProviderInfo provider, OpenAiChatConfiguration config)
    {
        if ((root["fetchedModelLimits"] as JsonObject)?[provider.Name] is not JsonObject cache ||
            cache["source"] is not JsonValue source || !source.TryGetValue<string>(out var origin) ||
            origin != Source(provider) || provider.Protocol != config.Protocol ||
            (cache["models"] as JsonObject)?[config.ApiModel] is not JsonObject entry ||
            DesktopProviderCatalog.BuildEndpoint(provider.BaseUrl, config.ApiModel, provider.Protocol) != config.Endpoint)
            return null;

        int? input = Positive(entry["Input"]);
        if (Positive(entry["Context"]) is not { } context) return input;
        var options = config.Options.Element;
        static int Read(JsonElement data, string key) =>
            data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var limit) &&
            limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out int value) && value > 0 ? value : 0;
        int reserve = Math.Max(Read(options, "max_tokens"), Math.Max(Read(options, "max_completion_tokens"), Read(options, "max_output_tokens")));
        if (options.TryGetProperty("generationConfig", out var generation))
            reserve = Math.Max(reserve, Read(generation, "maxOutputTokens"));
        if (options.TryGetProperty("options", out var ollama))
            reserve = Math.Max(reserve, Read(ollama, "num_predict"));
        return Math.Min(input ?? int.MaxValue, Math.Max(0, context - reserve));
    }
}

public sealed partial class DesktopRuntime
{
    private int? CompactInputCapacity(OpenAiChatConfiguration config)
    {
        if (config.CatalogProvider is null) return null;
        var root = ProviderRoot();
        var current = Providers(root).FirstOrDefault(candidate => candidate.Name == config.CatalogProvider);
        return current == null ? null : ModelCapacity.AvailableInput(root, current, config);
    }
}

public sealed partial class OpenAiChatConfiguration
{
    // A raw model ID can occur under several providers, even at the same endpoint.
    internal string? CatalogProvider { get; init; }
    internal int? CompactInputLimit { get; set; }

    internal void CheckCompactCapacity(JsonElement chat, JsonElement? definitions)
    {
        if (CompactInputLimit is not { } limit) return;
        long estimate = ContextTokenEstimate.CountRequest(chat, definitions);
        foreach (var row in chat.GetProperty("messages").EnumerateArray())
        {
            if (row.TryGetProperty("reasoning_content", out var reasoning) && reasoning.ValueKind == JsonValueKind.String)
                estimate += ContextTokenEstimate.CountText(reasoning.GetString()!);
        }
        if (estimate > limit)
            throw new CompactCapacityException((int)Math.Min(estimate, int.MaxValue), limit);
    }
}
