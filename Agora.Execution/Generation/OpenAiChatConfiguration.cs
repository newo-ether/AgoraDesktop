using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

// Only recognized catalog entries can opt a conversation into a provider cache.
// ChatGPT Account derives this directly from its authenticated transport.
internal enum OpenAiPromptCache { None, Official, Custom }

internal sealed record AccountTransportOptions(
    Uri Endpoint,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>> ResolveHeadersAsync,
    Func<CancellationToken, Task<bool>> ReauthorizeAsync,
    bool IsChatGptAccount,
    bool RetryRateLimit,
    bool IsOpenCodeAccount = false,
    Func<bool>? Current = null);

public sealed record ModelControls(bool Thinking, bool CanDisable, bool Budget, bool RequiredBudget,
    string[] Efforts, bool ServiceTier)
{
    internal static readonly ModelControls Unavailable = new(false, false, false, false, [], false);
}

public sealed class OpenAiChatConfiguration
{
    public Uri Endpoint { get; }
    public string Model { get; }
    public string ApiModel { get; }
    public JsonObjectPayload Options { get; }
    internal string? BearerToken { get; }
    internal IReadOnlyDictionary<string, string> Headers { get; }
    public ProviderProtocol Protocol { get; }
    internal string? MediaRoot { get; private init; }
    internal AccountTransportOptions? AccountTransport { get; init; }
    internal OpenAiPromptCache PromptCache { get; init; }

    public OpenAiChatConfiguration WithMediaRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Media root must be absolute.");
        return new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
        { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = Path.GetFullPath(root), InitialUserPrompt = InitialUserPrompt,
            ToolsDisabled = ToolsDisabled, OutputTextProjection = OutputTextProjection, PromptProjection = PromptProjection, RequestTokenBudget = RequestTokenBudget };
    }

    internal string ErrorLanguage { get; set; } = "en";
    internal bool ReplayReasoning { get; set; }
    public bool ResponsesApi => Protocol == ProviderProtocol.OpenAiResponses;
    private readonly Func<CancellationToken, ValueTask<string?>> systemPrompt;
    internal Func<CancellationToken, ValueTask<CompiledPrompt>>? PromptProjection { get; private init; }

    public OpenAiChatConfiguration(Uri endpoint, string model, string? bearerToken = null,
        JsonObjectPayload? options = null, Func<CancellationToken, ValueTask<string?>>? systemPrompt = null,
        IReadOnlyDictionary<string, string>? headers = null, bool responsesApi = false, ProviderProtocol? protocol = null,
        string? apiModel = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        Protocol = protocol ?? (responsesApi ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat);
        if (!Enum.IsDefined(Protocol)) throw new ArgumentException("Unknown Provider protocol.", nameof(protocol));
        Endpoint = endpoint;
        Model = model;
        ApiModel = apiModel ?? model;
        ArgumentException.ThrowIfNullOrWhiteSpace(ApiModel);
        Options = options ?? JsonObjectPayload.Empty;
        if (Options.Element.EnumerateObject().Any(p => p.Name is "model" or "messages" or "stream" or "input" or "system" or "contents" or "systemInstruction"))
            throw new ArgumentException("Provider options cannot replace compiled model, context or stream.", nameof(options));
        BearerToken = bearerToken;
        Headers = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase));
        this.systemPrompt = systemPrompt ?? (_ => ValueTask.FromResult<string?>(null));
        var validation = JsonNode.Parse(Options.Json)!.AsObject();
        validation["model"] = ApiModel;
        validation["stream"] = true;
        validation["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "validation" });
        _ = new OpenAiChatRequest(Endpoint, CompilePayload(JsonSerializer.SerializeToElement(validation)), BearerToken, Headers, protocol: Protocol);
    }

    internal JsonElement CompilePayload(JsonElement chat) => Protocol switch
    {
        ProviderProtocol.OpenAiResponses => OpenAiResponsesRequest.Compile(chat),
        ProviderProtocol.Anthropic => AnthropicRequest.Compile(chat),
        ProviderProtocol.Gemini => GeminiRequest.Compile(chat),
        ProviderProtocol.Ollama => OllamaRequest.Compile(chat),
        ProviderProtocol.OpenAiChat => chat,
        _ => throw new ArgumentOutOfRangeException(nameof(Protocol))
    };

    public OpenAiChatConfiguration WithConnection(Uri endpoint, string model, string? replacementCredential,
        Func<CancellationToken, ValueTask<string?>> promptResolver) =>
        new(endpoint, model, replacementCredential ??
            (Endpoint.Scheme == endpoint.Scheme && Endpoint.Authority == endpoint.Authority ? BearerToken : null),
            Options, promptResolver, Endpoint.Scheme == endpoint.Scheme && Endpoint.Authority == endpoint.Authority ? Headers : null, protocol: Protocol,
            apiModel: model == Model ? ApiModel : model)
        {
            CatalogProvider = model == Model && endpoint == Endpoint ? CatalogProvider : null,
            PromptCache = model == Model && endpoint == Endpoint ? PromptCache : OpenAiPromptCache.None,
            AccountTransport = replacementCredential is null && Endpoint.Scheme == endpoint.Scheme && Endpoint.Authority == endpoint.Authority ? AccountTransport : null,
            MediaRoot = MediaRoot
        };

    public OpenAiChatConfiguration WithOptions(JsonObjectPayload options, bool responsesApi) =>
        WithProtocolOptions(options, responsesApi ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat);

    public OpenAiChatConfiguration WithProtocolOptions(JsonObjectPayload options, ProviderProtocol protocol) =>
        new(Endpoint, Model, BearerToken, options, systemPrompt, Headers, protocol: protocol, apiModel: ApiModel)
        { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = MediaRoot, PromptProjection = PromptProjection, RequestTokenBudget = RequestTokenBudget };

    public OpenAiChatConfiguration WithResponsesApi(bool enabled) => WithOptions(Options, enabled);

    public OpenAiChatConfiguration WithSystemPrompt(Func<CancellationToken, ValueTask<string?>> resolver) =>
        new(Endpoint, Model, BearerToken, Options, resolver, Headers, protocol: Protocol, apiModel: ApiModel)
        { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = MediaRoot };

    internal OpenAiChatConfiguration WithPromptProjection(Func<CancellationToken, ValueTask<CompiledPrompt>> resolver) =>
        new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
        { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = MediaRoot, PromptProjection = resolver, RequestTokenBudget = RequestTokenBudget };

    internal async ValueTask<CompiledPrompt> ResolvePromptAsync(CancellationToken token) => PromptProjection is { } resolver
        ? await resolver(token).ConfigureAwait(false) : new(await systemPrompt(token).ConfigureAwait(false));

    public async ValueTask<string?> ResolveSystemPromptAsync(CancellationToken token = default) =>
        (await ResolvePromptAsync(token).ConfigureAwait(false)).System;

    internal Func<bool>? LocalFilesAvailable { get; set; }

    internal Func<ModelImagePolicy>? ImagePolicy { get; set; }
    internal Func<ExecutionContext, ImageTranscription>? Transcription { get; set; }
    internal ImageTranscription? PassTranscription { get; private set; }

    internal OpenAiChatConfiguration BeginImagePass(ExecutionContext context)
    {
        if (Transcription is null) return this;
        var pass = (OpenAiChatConfiguration)MemberwiseClone();
        pass.PassTranscription = Transcription(context);
        return pass;
    }

    internal int? RequestTokenBudget { get; private init; }
    internal OpenAiChatConfiguration WithContextBudget(int budget) => new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
    { CatalogProvider = CatalogProvider, PromptCache = PromptCache, AccountTransport = AccountTransport, MediaRoot = MediaRoot, PromptProjection = PromptProjection, RequestTokenBudget = budget };

    // A raw model ID can occur under several providers, even at the same endpoint.
    internal string? CatalogProvider { get; init; }
    internal int? CompactInputLimit { get; set; }

    internal void CheckCompactCapacity(JsonElement chat, JsonElement? definitions, int trailingMessages = 0)
    {
        if (CompactInputLimit is not { } limit) return;
        int estimate = ContextTokenEstimate.Measure(chat, definitions, ApiModel, InitialUserPrompt != null, trailingMessages).Total;
        if (estimate > limit)
            throw new CompactCapacityException(estimate, limit);
    }

    internal string? InitialUserPrompt { get; private init; }
    internal bool ToolsDisabled { get; private init; }
    internal CompactPlanProjection? Plan { get; set; }
    internal string? CompactPlanJson { get; set; }
    internal Func<string, bool, string>? OutputTextProjection { get; private init; }

    internal OpenAiChatConfiguration ForCompact(string prompt, bool preserve, Func<string, bool, string> outputProjection) =>
        new(Endpoint, Model, BearerToken, Options, preserve ? systemPrompt : _ => ValueTask.FromResult<string?>(prompt),
            Headers, protocol: Protocol, apiModel: ApiModel)
        {
            CatalogProvider = CatalogProvider, PromptCache = PromptCache,
            AccountTransport = AccountTransport,
            InitialUserPrompt = preserve ? prompt + "\n\n" + CompactDefaults.Control : CompactDefaults.Control,
            ToolsDisabled = true,
            OutputTextProjection = outputProjection,
            MediaRoot = MediaRoot,
            ErrorLanguage = ErrorLanguage,
            PromptProjection = preserve ? PromptProjection : null,
            ReplayReasoning = preserve && ReplayReasoning,
            Plan = preserve ? Plan : null,
            LocalFilesAvailable = preserve ? LocalFilesAvailable : null,
            ImagePolicy = ImagePolicy,
            Transcription = Transcription
        };

    public ThinkingProviderFamily ThinkingFamily() =>
        ModelThinkingCapabilities.FamilyFor(Protocol, CatalogProvider, Model, Endpoint.Host);

    public ModelThinkingCapability ThinkingCapability() =>
        ModelThinkingCapabilities.ForModel(ThinkingFamily(), ApiModel, ResponsesApi);

    public bool UsesPersistentReasoning(DesktopThinkingOptions settings)
    {
        if (!ResponsesApi) return false;
        var resolved = ResolveThinking(settings);
        return resolved.Enabled && resolved.Effort == DesktopThinkingOptions.PersistentEffort;
    }

    internal ResolvedThinking ResolveThinking(DesktopThinkingOptions settings)
    {
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        return ThinkingResolution.Resolve(ThinkingCapability(), requestedEnabled, settings.Effort,
            settings.BudgetEnabled, settings.BudgetTokens);
    }

    // Read the same protocol and model policy as ApplyGenerationControls. A caller's
    // explicit endpoint options take precedence over conversational overrides.
    public ModelControls ControlsFor(DesktopThinkingOptions settings)
    {
        var options = Options.Element;
        bool Has(string key) => options.TryGetProperty(key, out _);
        var off = ModelControls.Unavailable;
        var capability = ThinkingCapability();
        bool serviceTier = Protocol == ProviderProtocol.OpenAiResponses && !Has("service_tier");

        switch (Protocol)
        {
            case ProviderProtocol.OpenAiResponses:
                if (Has("reasoning")) return off with { ServiceTier = serviceTier };
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
                    capability.Efforts, serviceTier);
            case ProviderProtocol.Anthropic:
                bool hasControls = capability.SupportsEffort || capability.SupportsThinkingBudget;
                if (!hasControls || Has("thinking")) return off;
                bool requiredBudget = capability.SupportsThinkingBudget && !capability.SupportsEffort;
                string[] efforts = Has("output_config") ? [] : capability.Efforts;
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, requiredBudget,
                    efforts, false);
            case ProviderProtocol.Gemini:
                if (options.TryGetProperty("generationConfig", out var generation) &&
                    generation.ValueKind == JsonValueKind.Object && generation.TryGetProperty("thinkingConfig", out _))
                    return off;
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
                    capability.Efforts, false);
            case ProviderProtocol.Ollama:
                if (Has("think")) return off;
                return new(true, capability.CanDisableThinking, false, false, capability.Efforts, false);
        }

        if (Has("reasoning_effort") || Has("thinking") || Has("enable_thinking") || Has("thinking_budget") || Has("reasoning"))
            return off;
        return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
            capability.Efforts, false);
    }

    public DesktopThinkingOptions DisplayThinking(DesktopThinkingOptions settings)
    {
        var controls = ControlsFor(settings);
        var capability = ThinkingCapability();
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        bool effectiveEnabled = controls.Thinking && (!controls.CanDisable || requestedEnabled);
        string displayedEffort = controls.Efforts.Length == 0
            ? settings.Effort
            : !requestedEnabled && !controls.CanDisable
                ? capability.LowestEffort ?? settings.Effort
                : capability.NearestEffort(settings.Effort) ?? settings.Effort;
        return settings with
        {
            Enabled = effectiveEnabled,
            Effort = displayedEffort,
            BudgetEnabled = controls.Budget && (controls.RequiredBudget || settings.BudgetEnabled),
            ServiceTierEnabled = controls.ServiceTier && settings.ServiceTierEnabled
        };
    }

    public bool SupportsDeepSeekSearch => Protocol == ProviderProtocol.OpenAiChat && ApiModel == "deepseek-flash" &&
        ThinkingFamily() == ThinkingProviderFamily.DeepSeek;

    internal void ApplyGenerationControls(JsonObject options, DesktopThinkingOptions settings, bool configured) =>
        GenerationControls.Apply(options, settings, configured, Protocol, ApiModel, ThinkingFamily());

    internal static string MappedServiceTier(string tier, string model, bool official)
    {
        tier = DesktopThinkingOptions.NormalizeTier(tier);
        // Android OpenAiServiceTiers.mappedTier: a tier the model cannot take falls back to
        // the standard tier, and ultrafast degrades to fast when the model keeps that one.
        string[] supported = DesktopThinkingOptions.AvailableServiceTiers(model, official);
        if (supported.Contains(tier, StringComparer.Ordinal)) return tier;
        return tier switch
        {
            "flex" => "default",
            "ultrafast" => supported.Contains("fast", StringComparer.Ordinal) ? "fast" : "default",
            "fast" => supported.Contains("ultrafast", StringComparer.Ordinal) ? "ultrafast" : "default",
            _ => "default"
        };
    }
}
