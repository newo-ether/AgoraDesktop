using Agora.Runtime;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public static IReadOnlyList<string> WebProviders => WebSearchConfiguration.WebProviders;
    public static string WebProviderName(string provider) => WebSearchConfiguration.WebProviderName(provider);
    public bool WebSearchEnabled => ReadSwitch("webSearchEnabled", true);
    public int WebSearchLimit => SettingInt(Settings.Read().Element, "webSearchNumResults", 5, 1, 10);
    private WebSearchConfiguration? searchConfiguration;
    public WebSearchConfiguration SearchConfiguration => LazyInitializer.EnsureInitialized(ref searchConfiguration,
        () => new WebSearchConfiguration(Settings, vault is ISystemProviderKeyVault));

    public string WebSearchProvider => SearchConfiguration.WebSearchProvider;
    public string WebSearchBaseUrl => SearchConfiguration.WebSearchBaseUrl;
    public string ReadWebKey(string provider) => SearchConfiguration.ReadWebKey(provider);
    public void SaveWebKey(string provider, string secret) => SearchConfiguration.SaveWebKey(provider, secret);

    private IEnumerable<AgentTool> WebTools(string id)
    {
        int max = WebSearchLimit;
        bool Enabled() => ChatSwitch(id, "webSearchEnabled");
        yield return new AgentTool("web_search", "Search the web for current information. Use this to find facts, news, or data not in your training set.",
            new JsonObjectPayload($$$"""{"type":"object","properties":{"query":{"type":"string","description":"The search query to execute."},"num_results":{"type":"integer","minimum":1,"maximum":{{{max}}},"default":{{{max}}}}},"required":["query"]}"""),
            async (args, token) =>
            {
                if (!Enabled()) return new("Web Search is disabled.", true);
                string provider = WebSearchProvider;
                string label = provider == "brave" ? "Brave Search" : WebProviderName(provider);
                var query = args.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
                var envelope = new JsonObject { ["type"] = "web_search", ["provider"] = label, ["query"] = query };
                if (string.IsNullOrWhiteSpace(query)) return WebSearch.Failure(envelope, "no_query");
                int count = Math.Min(max, WebSearchLimit);
                if (args.TryGetProperty("num_results", out var value) && int.TryParse(value.ToString(), out int n)) count = Math.Clamp(n, 1, count);
                var key = ReadWebKey(provider);
                if (provider is not ("duckduckgo" or "searxng" or "exa") && string.IsNullOrWhiteSpace(key))
                    return WebSearch.Failure(envelope, "no_api_key");
                try
                {
                    using var client = ownsHttp ? CreateNetworkClient(web: true, publicOnly: provider != "searxng") : null;
                    return await WebSearch.SearchAsync(client ?? http, provider, key, WebSearchBaseUrl, query, count, envelope, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return WebSearch.Failure(envelope, "search_error", error); }
            });
        yield return new AgentTool("web_fetch", "Fetch and read the full text of a web page. Use after web_search when more detail is needed.",
            new JsonObjectPayload("""{"type":"object","properties":{"url":{"type":"string","description":"HTTP(S) URL of the page to fetch."},"maxChars":{"type":"integer","minimum":1,"maximum":100000,"default":8000,"description":"If truncated is true, call again with a larger maxChars."}},"required":["url"]}"""),
            async (args, token) =>
            {
                if (!Enabled()) return new("Web Search is disabled.", true);
                var url = args.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var envelope = new JsonObject { ["type"] = "web_fetch", ["url"] = url };
                if (string.IsNullOrWhiteSpace(url)) return WebSearch.Failure(envelope, "no_url");
                int limit = args.TryGetProperty("maxChars", out var v) && int.TryParse(v.ToString(), out int n) ? Math.Clamp(n, 1, 100000) : 8000;
                try
                {
                    using var client = ownsHttp ? CreateNetworkClient(web: true, publicOnly: true) : null;
                    var uri = WebTransport.Validate(url, true);
                    string html = await WebTransport.ReadAsync(client ?? http,
                        () => new HttpRequestMessage(HttpMethod.Get, uri), token, followRedirects: true).ConfigureAwait(false);
                    string text = WebSearch.ReadableText(html);
                    if (limit < text.Length && char.IsHighSurrogate(text[limit - 1])) limit--;
                    envelope["text"] = text[..Math.Min(limit, text.Length)];
                    envelope["truncated"] = text.Length > limit;
                    envelope["totalChars"] = text.Length;
                    return new(envelope.ToJsonString());
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return WebSearch.Failure(envelope, "fetch_error", error); }
            });
    }

    private OpenAiChatConfiguration ConfigurePlan(OpenAiChatConfiguration config, string? id)
    {
        if (id != null && PlanAfterCompact && !DisabledGroups(ChatSettings(id)).Contains("todo"))
            config.Plan = new(TodoEnabled, GoalEnabled);
        return config;
    }

    public bool PlanAfterCompact => ReadSwitch("planAfterCompact", true);
    public bool TodoEnabled => ReadSwitch("todoEnabled", true);
    public bool GoalEnabled => ReadSwitch("goalEnabled", true);

    public static ConversationPlan ReadPlan(StoredConversation? chat) => ConversationPlanTools.ReadPlan(chat);

    private IEnumerable<AgentTool> PlanTools(string id) =>
        new ConversationPlanTools(Host, Store, () => TodoEnabled, () => GoalEnabled,
            chat => !DisabledGroups(ChatSettings(chat)).Contains("todo")).Definitions(id);

    internal static string? StreamingMcpId(string args) => McpToolDiscovery.StreamingMcpId(args);
    public (string Target, string Name)? McpPresentation(string arguments) =>
        McpToolDiscovery.Presentation(McpServers, arguments);

    private IEnumerable<AgentTool> McpDirectoryTools(string conversationId) =>
        new McpToolDiscovery(McpServers, () => !DisabledGroups(ChatSettings(conversationId)).Contains("mcp"))
            .Definitions();

    public McpServerCatalog McpServers { get; }
    public IReadOnlyList<McpServerConfiguration> McpConfigurations => McpServers.Configurations;
    public bool McpToolsEnabled => McpServers.Enabled;
    public Task SetMcpToolsEnabledAsync(bool enabled) => McpServers.SetEnabledAsync(enabled);
    public Task SaveMcpAsync(McpServerConfiguration configuration, CancellationToken token = default) =>
        McpServers.SaveAsync(configuration, token);
    public Task RemoveMcpAsync(string id, CancellationToken token = default) => McpServers.RemoveAsync(id, token);
    public Task RefreshMcpServerAsync(string id, CancellationToken token = default) => McpServers.RefreshAsync(id, token);
    public Task RefreshMcpAsync(CancellationToken token = default) => McpServers.RefreshAllAsync(token);
}
