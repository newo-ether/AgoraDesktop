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

public sealed partial class OpenAiChatConfiguration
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
}

// Context is rebuilt from one immutable graph for each dispatch, never from UI grouping.
public sealed partial class OpenAiChatGeneration(SqliteConversationStore store, OpenAiChatClient client)
{
    internal Func<ExecutionContext, OpenAiChatConfiguration, AgentToolRegistry?, Task>? ToolBoundaryPreparation { get; set; }
    private readonly SqliteConversationStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly OpenAiChatWorker worker = new(client);

    internal PreparedGuidance Prepare(DirectSendRequest request, OpenAiChatConfiguration configuration, AgentToolRegistry? tools = null) =>
        new(request, context => ExecuteAsync(context, configuration, tools));

    public Task<SendReceipt> SendOrQueueAsync(ConversationRuntime conversation, JsonObjectPayload input,
        Func<JsonObjectPayload, DirectSendRequest> buildRequest, OpenAiChatConfiguration configuration,
        CancellationToken token = default, AgentToolRegistry? tools = null) =>
        SendOrQueuePreparedAsync(conversation, input, buildRequest, configuration, token, tools, null);

    internal Task<SendReceipt> SendOrQueuePreparedAsync(ConversationRuntime conversation, JsonObjectPayload input,
        Func<JsonObjectPayload, DirectSendRequest> buildRequest, OpenAiChatConfiguration configuration,
        CancellationToken token, AgentToolRegistry? tools, Func<Task<PreparedGuidance?>>? prepare) =>
        conversation.SendOrQueuePreparedAsync(input, buildRequest, context => ExecuteAsync(context, configuration, tools), prepare, token);

    public Task<ExecutionRun?> SendAsync(ConversationRuntime conversation, DirectSendRequest request,
        OpenAiChatConfiguration configuration, CancellationToken cancellationToken = default, AgentToolRegistry? tools = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuration);
        return conversation.SendAsync(request, context => ExecuteAsync(context, configuration, tools), cancellationToken);
    }
}
