using Agora.Runtime;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public static IReadOnlyList<string> WebProviders => WebSearchConfiguration.WebProviders;
    public static string WebProviderName(string provider) => WebSearchConfiguration.WebProviderName(provider);
    public bool WebSearchEnabled => controls.WebSearchEnabled;
    public int WebSearchLimit => GenerationPreferences.SettingInt(Settings.Read().Element, "webSearchNumResults", 5, 1, 10);
    private WebSearchConfiguration? searchConfiguration;
    public WebSearchConfiguration SearchConfiguration => LazyInitializer.EnsureInitialized(ref searchConfiguration,
        () => new WebSearchConfiguration(Settings, providerState.Keys.Vault is ISystemProviderKeyVault));

    public string WebSearchProvider => SearchConfiguration.WebSearchProvider;
    public string WebSearchBaseUrl => SearchConfiguration.WebSearchBaseUrl;
    public string ReadWebKey(string provider) => SearchConfiguration.ReadWebKey(provider);
    public void SaveWebKey(string provider, string secret) => SearchConfiguration.SaveWebKey(provider, secret);

    public const string DefaultTranscriptionPrompt = ImageTools.DefaultTranscriptionPrompt;
    public IReadOnlyList<DesktopModelReference> ImageGenerationModels() => imageTools.ImageGenerationModels();

    private IEnumerable<AgentTool> WebTools(string id) =>
        new WebSearchTools(() => SearchConfiguration, chat => ChatSwitch(chat, "webSearchEnabled"),
            () => WebSearchLimit, http, ownsHttp ? publicOnly => CreateNetworkClient(web: true, publicOnly) : null)
            .Definitions(id);

    private OpenAiChatConfiguration ConfigurePlan(OpenAiChatConfiguration config, string? id)
    {
        if (id != null && PlanAfterCompact && !ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("todo"))
            config.Plan = new(TodoEnabled, GoalEnabled);
        return config;
    }

    public bool PlanAfterCompact => ReadSwitch("planAfterCompact", true);
    public bool TodoEnabled => ReadSwitch("todoEnabled", true);
    public bool GoalEnabled => ReadSwitch("goalEnabled", true);

    public static ConversationPlan ReadPlan(StoredConversation? chat) => ConversationPlanTools.ReadPlan(chat);

    private IEnumerable<AgentTool> PlanTools(string id) =>
        new ConversationPlanTools(Host, Store, () => TodoEnabled, () => GoalEnabled,
            chat => !ChatToolGroups.DisabledGroups(controls.ChatSettings(chat)).Contains("todo")).Definitions(id);

    internal static string? StreamingMcpId(string args) => McpToolDiscovery.StreamingMcpId(args);
    public (string Target, string Name)? McpPresentation(string arguments) =>
        McpToolDiscovery.Presentation(McpServers, arguments);

    private IEnumerable<AgentTool> McpDirectoryTools(string conversationId) =>
        new McpToolDiscovery(McpServers, () => !ChatToolGroups.DisabledGroups(controls.ChatSettings(conversationId)).Contains("mcp"))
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
