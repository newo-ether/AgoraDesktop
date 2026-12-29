using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed record DesktopProviderPreset(string ModelId, string ApiModel, string ProviderName, ProviderProtocol Protocol,
    Uri? Endpoint, JsonObjectPayload Options, string? UnavailableReason, string? BaseUrl = null)
{
    internal OpenAiPromptCache PromptCache { get; init; }

    /// <summary>
    /// A Provider row that carries no model. It lets every supported Provider be
    /// picked even when the phone never enabled a model for it; the model field
    /// stays editable and the endpoint is derived from <see cref="BaseUrl"/>.
    /// </summary>
    public bool IsProviderEntry => ApiModel.Length == 0;

    public override string ToString() => IsProviderEntry ? ProviderName
        : string.IsNullOrEmpty(ProviderName) ? ModelId : ProviderName + ": " + ApiModel;

    public OpenAiChatConfiguration CreateConfiguration(string? credential = null) => UnavailableReason is not null || Endpoint is null
        ? throw new InvalidOperationException(UnavailableReason ?? "Provider endpoint is missing.")
        : new(Endpoint, ModelId, credential, Options, protocol: Protocol, apiModel: ApiModel) { PromptCache = PromptCache };
}

// Imported structures are read-only suggestions until the local connection editor explicitly saves one.
public static class DesktopProviderCatalog
{
    /// <summary>
    /// The remote catalog in the phone's canonical order. Google first, then the
    /// API-key Providers, the two sign-in accounts and the local-model Providers.
    /// </summary>
    private static readonly (string Name, string BaseUrl, ProviderProtocol Protocol, string? Unavailable)[] BuiltIns =
    [
        ("Google", "https://generativelanguage.googleapis.com/v1beta", ProviderProtocol.Gemini, null),
        ("OpenAI", "https://api.openai.com/v1", ProviderProtocol.OpenAiChat, null),
        ("ChatGPT Account", "https://api.openai.com/v1", ProviderProtocol.OpenAiResponses, null),
        ("Anthropic", "https://api.anthropic.com/v1", ProviderProtocol.Anthropic, null),
        ("DeepSeek", "https://api.deepseek.com", ProviderProtocol.OpenAiChat, null),
        ("DeepSeek Account", "https://api.deepseek.com", ProviderProtocol.OpenAiChat, null),
        (OpenCodeAccount.ProviderDisplayName, OpenCodeAccount.GoBaseUrl, ProviderProtocol.OpenAiChat, null),
        ("Qwen", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", ProviderProtocol.OpenAiChat, null),
        ("Groq", "https://api.groq.com/openai/v1", ProviderProtocol.OpenAiChat, null),
        ("Ollama", "", ProviderProtocol.Ollama, null),
        ("Open Router", "https://openrouter.ai/api/v1", ProviderProtocol.OpenAiChat, null),
        ("OpenCode Go", "https://opencode.ai/zen/go/v1", ProviderProtocol.OpenAiChat, null),
        ("Local", "", ProviderProtocol.Ollama, "Local model execution is not supported on this desktop.")
    ];

    /// <summary>
    /// The built-in providers a desktop user can actually configure. Only the Local runner is
    /// excluded because the desktop has no local model execution.
    /// </summary>
    internal static IReadOnlyList<(string Name, string BaseUrl, ProviderProtocol Protocol)> ConfigurableBuiltIns =>
        [.. BuiltIns.Where(b => b.Unavailable is null).Select(b => (b.Name, b.BaseUrl, b.Protocol))];

    public static bool IsAccountProvider(string? name) =>
        string.Equals(name, ChatGptAccount.ProviderDisplayName, StringComparison.Ordinal) ||
        string.Equals(name, DeepSeekAccount.ProviderDisplayName, StringComparison.Ordinal) ||
        name == OpenCodeAccount.ProviderDisplayName;

    // A saved or imported URL is never an authority for sending a browser login.
    // A custom API-key provider can legitimately have the same display name.
    internal static (string BaseUrl, ProviderProtocol Protocol) AccountTarget(DesktopProviderInfo provider)
    {
        if (!provider.IsAccountProvider) throw new ArgumentException("Expected a built-in account.", nameof(provider));
        var target = BuiltIns.Single(option => option.Name == provider.Name);
        return (target.BaseUrl, target.Protocol);
    }

    internal static OpenAiPromptCache PromptCacheFor(string provider, bool builtIn, bool? enabled) =>
        builtIn ? provider == "OpenAI" ? OpenAiPromptCache.Official : OpenAiPromptCache.None
            : enabled == false ? OpenAiPromptCache.None : OpenAiPromptCache.Custom;

    /// <summary>Only what the archive carries; an empty archive yields no presets.</summary>
    public static IReadOnlyList<DesktopProviderPreset> Read(JsonObject portable) => Imported(portable);

    /// <summary>
    /// The selectable catalog: the imported presets first, then one model-less row
    /// for every supported Provider so the phone's whole Provider list is offered
    /// even when no model was ever enabled for it.
    /// </summary>
    public static IReadOnlyList<DesktopProviderPreset> ReadCatalog(JsonObject portable)
    {
        var presets = Imported(portable).ToList();
        var known = presets.Select(preset => preset.ProviderName).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, baseUrl, protocol, unavailable) in BuiltIns)
            if (!known.Contains(name))
                presets.Add(new(name, "", name, protocol, null, JsonObjectPayload.Empty, unavailable, baseUrl));
        return presets;
    }

    private static List<DesktopProviderPreset> Imported(JsonObject portable)
    {
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in new[] { "enabledModels", "customModels" })
            if (portable[key] is JsonArray list)
                foreach (string model in list.Select(value => value!.GetValue<string>())) models.Add(model);
        foreach (string key in new[] { "selectedModel", "contextCompactModel" })
            if (Text(portable, key) is { Length: > 0 } model) models.Add(model);
        var providers = portable["customProviders"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        return models.Order(StringComparer.Ordinal).Select(model => Resolve(portable, providers, model)).ToList();
    }

    private static DesktopProviderPreset Resolve(JsonObject portable, JsonObject[] providers, string model)
    {
        var matches = providers.SelectMany(provider => new[] { Text(provider, "id"), Text(provider, "name") }
            .Concat(provider["legacyNames"]?.AsArray().Select(value => value!.GetValue<string>()) ?? [])
            .Where(reference => !string.IsNullOrWhiteSpace(reference) && model.StartsWith(reference + ":", StringComparison.Ordinal))
            .Select(reference => (Provider: provider, Prefix: reference!))).OrderByDescending(match => match.Prefix.Length).ToArray();
        var custom = matches.FirstOrDefault();
        string providerName, apiModel, modelId = model;
        string? baseUrl, unavailable = null;
        ProviderProtocol protocol = ProviderProtocol.OpenAiChat;
        var options = new JsonObject();
        if (custom.Provider is { } provider)
        {
            if (matches.Any(match => match.Prefix.Length == custom.Prefix.Length && !ReferenceEquals(match.Provider, provider)))
                unavailable = "The model matches more than one imported Provider.";
            providerName = Text(provider, "name")!;
            apiModel = model[(custom.Prefix.Length + 1)..];
            modelId = (Text(provider, "id") ?? providerName) + ":" + apiModel;
            protocol = (Text(provider, "protocol") ?? "openai").ToLowerInvariant() switch
            {
                "openai" => Flag(provider, "responsesApiEnabled", false) ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat,
                "anthropic" or "claude" => ProviderProtocol.Anthropic,
                "google" or "gemini" => ProviderProtocol.Gemini,
                _ => ProviderProtocol.OpenAiChat
            };
            if (Text(provider, "protocol") is { } selected && selected.ToLowerInvariant() is not ("openai" or "anthropic" or "claude" or "google" or "gemini"))
                unavailable = "This imported Provider protocol is not supported.";
            if (protocol == ProviderProtocol.Anthropic && Flag(provider, "anthropicCacheEnabled", true))
                options["cache_control"] = new JsonObject { ["type"] = "ephemeral", ["ttl"] = Text(provider, "anthropicCacheTtl") ?? "1h" };
            baseUrl = Text(portable["providerBaseUrls"] as JsonObject, providerName);
        }
        else
        {
            int separator = model.IndexOf(':');
            providerName = separator < 0 ? "" : model[..separator];
            apiModel = separator < 0 ? model : model[(separator + 1)..];
            var builtin = providerName switch
            {
                "OpenAI" => ("https://api.openai.com/v1", Flag(portable, "openAiResponsesApiEnabled", false) ? ProviderProtocol.OpenAiResponses : ProviderProtocol.OpenAiChat),
                "ChatGPT Account" => ("https://api.openai.com/v1", ProviderProtocol.OpenAiResponses),
                "Anthropic" => ("https://api.anthropic.com/v1", ProviderProtocol.Anthropic),
                "Google" => ("https://generativelanguage.googleapis.com/v1beta", ProviderProtocol.Gemini),
                "DeepSeek" => ("https://api.deepseek.com", ProviderProtocol.OpenAiChat),
                "DeepSeek Account" => ("https://api.deepseek.com", ProviderProtocol.OpenAiChat),
                OpenCodeAccount.ProviderDisplayName => (OpenCodeAccount.GoBaseUrl, ProviderProtocol.OpenAiChat),
                "Qwen" => ("https://dashscope-intl.aliyuncs.com/compatible-mode/v1", ProviderProtocol.OpenAiChat),
                "Groq" => ("https://api.groq.com/openai/v1", ProviderProtocol.OpenAiChat),
                "Open Router" => ("https://openrouter.ai/api/v1", ProviderProtocol.OpenAiChat),
                "OpenCode Go" => ("https://opencode.ai/zen/go/v1", ProviderProtocol.OpenAiChat),
                "Ollama" => ("", ProviderProtocol.Ollama),
                _ => ("", ProviderProtocol.OpenAiChat)
            };
            protocol = builtin.Item2;
            baseUrl = providerName == OpenCodeAccount.ProviderDisplayName
                ? OpenCodeAccount.GoBaseUrl : Text(portable["providerBaseUrls"] as JsonObject, providerName) ?? builtin.Item1;
            if (builtin.Item1.Length == 0 && providerName != "Ollama")
                unavailable = providerName == "Local" ? "Local model execution is not supported on this desktop." : "The imported model has no supported Provider identity.";
            if (protocol == ProviderProtocol.Anthropic && Flag(portable, "anthropicCacheEnabled", true))
                options["cache_control"] = new JsonObject { ["type"] = "ephemeral", ["ttl"] = Text(portable, "anthropicCacheTtl") ?? "1h" };
        }
        if (string.IsNullOrWhiteSpace(apiModel)) unavailable = "The imported API model name is empty.";
        Uri? endpoint = null;
        if (unavailable is null)
        {
            try { endpoint = Endpoint(baseUrl, apiModel, protocol); }
            catch (ArgumentException error) { unavailable = error.Message; }
        }
        return new(modelId, apiModel, providerName, protocol, endpoint, new JsonObjectPayload(options.ToJsonString()), unavailable)
        {
            PromptCache = PromptCacheFor(providerName, custom.Provider is null,
                custom.Provider?["anthropicCacheEnabled"]?.GetValue<bool>())
        };
    }

    /// <summary>The chat endpoint for a Provider's base URL and model.</summary>
    public static Uri BuildEndpoint(string? value, string model, ProviderProtocol protocol) => Endpoint(value, model, protocol);

    private static Uri Endpoint(string? value, string model, ProviderProtocol protocol)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Set a valid secret-free HTTP base URL for this Provider.");
        string suffix = protocol switch
        {
            ProviderProtocol.OpenAiResponses => "/responses",
            ProviderProtocol.Anthropic => "/messages",
            ProviderProtocol.Gemini => "/models/" + Uri.EscapeDataString(model) + ":streamGenerateContent?alt=sse",
            ProviderProtocol.Ollama => "/api/chat",
            _ => "/chat/completions"
        };
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + suffix);
    }

    private static string? Text(JsonObject? value, string key) => value?[key] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
    private static bool Flag(JsonObject value, string key, bool fallback) => value[key]?.GetValue<bool>() ?? fallback;
}

public sealed partial class DesktopRuntime
{
    public IReadOnlyList<DesktopProviderPreset> ReadProviderPresets() => DesktopProviderCatalog.ReadCatalog(
        NativeSettingsArchive.Capture(JsonNode.Parse(Settings.Read().Json)!.AsObject()).Values);
}
