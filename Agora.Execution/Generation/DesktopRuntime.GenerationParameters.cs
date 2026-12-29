using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private readonly ConcurrentDictionary<string, GenerationParameters> draftGenerationParameters = new(StringComparer.Ordinal);

    public GenerationParameters ReadGenerationParameters(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var conversation = Store.ReadChatHeader(conversationId);
        if (conversation is null)
        {
            if (draftGenerationParameters.TryGetValue(conversationId, out var draft)) return draft;
            // Remote draft admission stages one atomic chat patch, including first-turn sampling options.
            return draftControls.TryGetValue(conversationId, out var controls) && controls.ContainsKey("contextWindow")
                ? GenerationParameters.Read(JsonSerializer.SerializeToElement(controls)) : new();
        }
        return GenerationParameters.FromConversation(conversation);
    }

    public int? ModelContextOverride(DesktopModelReference model) => ModelContextDefaults.Saved(Settings.Read().Element, model);

    public GenerationParameters ReadGenerationDefaults(DesktopModelReference? model = null) =>
        GenerationDefaults(Settings.Read().Element, model);

    private static GenerationParameters GenerationDefaults(JsonElement settings, DesktopModelReference? model)
    {
        var global = GenerationParameters.NormalizeContext(SettingInt(settings, "contextTokenBudget", 262144, int.MinValue, int.MaxValue));
        var defaults = new JsonObject { ["contextWindow"] = ModelContextDefaults.Resolve(settings, model, global) };
        foreach (string key in GenerationParameters.Fields.Where(key => key != "contextWindow"))
        {
            string name = "default" + char.ToUpperInvariant(key[0]) + key[1..];
            if (settings.TryGetProperty(name, out var value))
                defaults[key] = JsonNode.Parse(value.GetRawText());
        }
        return GenerationParameters.Read(JsonSerializer.SerializeToElement(defaults));
    }

    public Task SetGenerationParametersAsync(string conversationId, GenerationParameters parameters, CancellationToken token = default)
    {
        parameters.Validate();
        return Host.OpenConversation(conversationId).MutateIdleGraphAsync(() =>
        {
            if (Store.ReadChatHeader(conversationId) is null) draftGenerationParameters[conversationId] = parameters;
            else Store.SetConversationGenerationParameters(conversationId, parameters, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        }, token);
    }

    internal static DesktopModelReference ContextModel(OpenAiChatConfiguration config) =>
        new(config.CatalogProvider ?? "", config.ApiModel);

    public int EffectiveContextWindow(string? conversationId, OpenAiChatConfiguration? configuration = null)
    {
        if (conversationId != null && ReadGenerationParameters(conversationId).ContextWindow is int budget)
            return GenerationParameters.NormalizeContext(budget);
        var model = configuration == null ? null : ContextModel(configuration);
        if (model == null && conversationId != null && Store.ReadChatHeader(conversationId)?.ModelId is string id)
            model = DesktopModelReference.TryParse(id, out var reference) ? reference : new("", id);
        return ReadGenerationDefaults(model).ContextWindow!.Value;
    }

    private OpenAiChatConfiguration ResolveGenerationParameters(OpenAiChatConfiguration configuration, string? conversationId)
    {
        var overrides = conversationId is null ? new GenerationParameters() : ReadGenerationParameters(conversationId);
        var values = overrides.Inherit(ReadGenerationDefaults(ContextModel(configuration)));
        var budget = overrides.ContextWindow is int chat ? GenerationParameters.NormalizeContext(chat) : values.ContextWindow!.Value;
        var options = JsonNode.Parse(configuration.Options.Json)!.AsObject();
        foreach (var (value, wire) in new[] { (values.Temperature, "temperature"), (values.TopP, "top_p"),
            (values.FrequencyPenalty, "frequency_penalty"), (values.PresencePenalty, "presence_penalty"), ((double?)values.MaxTokens, "max_tokens") })
        {
            if (value is null) continue;
            bool penalty = wire is "frequency_penalty" or "presence_penalty";
            if (penalty && configuration.Protocol is ProviderProtocol.Anthropic or ProviderProtocol.Ollama or ProviderProtocol.OpenAiResponses) continue;
            string? nested = configuration.Protocol == ProviderProtocol.Gemini ? "generationConfig" : configuration.Protocol == ProviderProtocol.Ollama ? "options" : null;
            string target = configuration.Protocol == ProviderProtocol.Gemini ? wire switch
            { "top_p" => "topP", "max_tokens" => "maxOutputTokens", "frequency_penalty" => "frequencyPenalty", "presence_penalty" => "presencePenalty", _ => wire }
                : configuration.Protocol == ProviderProtocol.Ollama && wire == "max_tokens" ? "num_predict" : wire;
            if (nested is not null && options[nested] is JsonObject container) container.Remove(target);
            if (configuration.ResponsesApi && wire == "max_tokens") options.Remove("max_output_tokens");
            options[wire] = wire == "max_tokens" ? JsonValue.Create(checked((int)value.Value)) : JsonValue.Create(value.Value);
        }
        ApplyGenerationControls(configuration, options, conversationId);
        return configuration.WithProtocolOptions(new JsonObjectPayload(options.ToJsonString()), configuration.Protocol)
            .WithContextBudget(budget);
    }
}

public sealed partial class OpenAiChatConfiguration
{
    internal int? RequestTokenBudget { get; private init; }
    internal OpenAiChatConfiguration WithContextBudget(int budget) => new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
    { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = MediaRoot, PromptProjection = PromptProjection, RequestTokenBudget = budget };
}
