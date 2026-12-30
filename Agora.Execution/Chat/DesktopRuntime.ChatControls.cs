using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ChatTool(string Name, string Description, int Tokens);
public sealed record ChatToolGroup(string Id, string Label, bool Enabled, IReadOnlyList<ChatTool> Tools,
    bool FeatureOff = false, string? Unavailable = null, bool CatalogEnabled = false);

public sealed partial class DesktopRuntime
{
    private const string HistoryGroup = ChatToolGroups.HistoryGroup;
    public bool AccessPastConversations => ReadSwitch("accessPastConversations", true);
    public int SearchMatchLimit => GenerationPreferences.SettingInt(Settings.Read().Element, "searchMatchLimit", 10, 5, 30);
    public int SearchContextWindow => GenerationPreferences.SettingInt(Settings.Read().Element, "searchContextWindow", 8, 4, 32);

    // Drawer search is a local user action, independent of permission to expose history to a model.
    public IReadOnlyList<HistoryHit> SearchDrawerMessages(string query, CancellationToken token) =>
        ConversationHistoryTools.HistoryHits(Store, query.Trim(), 20, new(), token);

    private bool CanReadHistory(string caller) => AccessPastConversations && !Store.IsAgent(caller) &&
        !ChatToolGroups.DisabledGroups(controls.ChatSettings(caller)).Contains(HistoryGroup);

    private IEnumerable<AgentTool> HistoryTools(string caller) =>
        new ConversationHistoryTools(Store, CanReadHistory, () => ReadChatCatalog(), ReadGeneratingConversations,
            () => SearchMatchLimit, () => SearchContextWindow).ForCaller(caller);

    public static IReadOnlyList<int> QuestionTimeouts { get; } = Array.AsReadOnly(new[] { 1, 2, 5, 10, 15, 30, 60 });

    public int QuestionTimeoutMinutes
    {
        get
        {
            int value = GenerationPreferences.SettingInt(Settings.Read().Element, "askUserTimeoutMinutes", 5, 1, 60);
            return QuestionTimeouts.Contains(value) ? value : 5;
        }
    }

    public DesktopThinkingOptions ReadChatThinking(string id) => controls.ReadChatThinking(id);
    public bool ChatSwitch(string id, string key) => controls.ChatSwitch(id, key);
    public Task SetChatSwitchAsync(string id, string key, bool enabled) => controls.SetChatSwitchAsync(id, key, enabled);
    public Task SetChatLevelAsync(string id, string key, string level) => controls.SetChatLevelAsync(id, key, level);
    public Task SetChatToolGroupAsync(string id, string group, bool enabled) => controls.SetChatToolGroupAsync(id, group, enabled);

    private sealed record Group(string Id, string Label, bool Enabled, AgentTool[] Entries);

    private IEnumerable<Group> ToolGroups(string id, OpenAiChatConfiguration config, bool automation, JsonObject settings)
    {
        var disabled = ChatToolGroups.DisabledGroups(settings);
        var memory = new List<AgentTool>();
        if (ReadSwitch("accessSavedMemories", true)) memory.AddRange(InstructionTools.Saved(Memories, "memory", () => ReadSwitch("accessSavedMemories", true)));
        if (ReadSwitch("accessActiveMemory", true)) memory.AddRange(InstructionTools.Active(ActiveMemory, () => ReadSwitch("accessActiveMemory", true)));
        yield return new("memory", "Memory", !disabled.Contains("memory"), [.. memory]);
        yield return new("skills", "Skills", !disabled.Contains("skills"),
            [.. InstructionTools.Saved(Skills, "skill", () => SkillReadEnabled, () => SkillModifyEnabled)]);
        if (!Store.IsAgent(id))
            yield return new(HistoryGroup, "Conversation Search", !disabled.Contains(HistoryGroup),
                AccessPastConversations ? [.. HistoryTools(id)] : []);
        yield return new("web", "Web Search", WebSearchEnabled && (settings["webSearchEnabled"]?.GetValue<bool>() ?? true),
            WebSearchEnabled ? [.. WebTools(id)] : []);
        yield return new("terminal", "Shell", settings["shellEnabled"]?.GetValue<bool>() ?? true,
            ShellEnabled ? [.. shellTools.Definitions(id, automation).Entries] : []);
        yield return new("image", "Image Generation", !disabled.Contains("image"), [.. imageTools.Definitions(id)]);
        yield return new("todo", "Plan", !disabled.Contains("todo"), [.. PlanTools(id)]);
        if (!automation && !Store.IsAgent(id))
            yield return new("subagent", "Subagents", !disabled.Contains("subagent"), SubagentsEnabled ? [.. agents.Definitions(id)] : []);
        if (!automation && !Store.IsAgent(id))
            yield return new("automation", "Automation", !disabled.Contains("automation"),
                AutomationToolsEnabled ? [.. this.automation.Definitions(id, config, () => AutomationToolsEnabled)] : []);
        yield return new("ask_user", "Interaction", !disabled.Contains("ask_user"), ReadSwitch("askUserEnabled", true)
            ? [Questions.Tool(id, async source =>
            {
                // Android DeferredAnswer: the readable text rides with its structured source.
                var payload = new JsonObjectPayload(new JsonObject { ["text"] = source.AskUserReadableText(),
                    ["source"] = MessageSource.Encode(source) }.ToJsonString());
                var receipt = await SendInputOrQueueAsync(id, payload, config).ConfigureAwait(false);
                if (receipt.Run is null && !receipt.Queued) throw new InvalidOperationException("Question answer was not accepted.");
            }, () => ReadSwitch("askUserEnabled", true), () => TimeSpan.FromMinutes(QuestionTimeoutMinutes), automation)] : []);
        yield return new("mcp", "MCP", !disabled.Contains("mcp"), [.. McpDirectoryTools(id)]);
    }

    public ChatToolGroup[] ChatTools(string id, OpenAiChatConfiguration config)
    {
        // A disabled feature has no switch in the sheet. An available group that was
        // turned off just for this chat keeps its switch so it can be turned back on.
        bool FeatureOff(string key) => key switch
        {
            "memory" => !ReadSwitch("accessSavedMemories", true) && !ReadSwitch("accessActiveMemory", true),
            "skills" => !SkillReadEnabled && !SkillModifyEnabled,
            HistoryGroup => !AccessPastConversations,
            "web" => !WebSearchEnabled,
            "terminal" => !ShellEnabled,
            "image" => !ReadSwitch("imageGenEnabled", false),
            "todo" => !TodoEnabled && !GoalEnabled,
            "subagent" => !SubagentsEnabled,
            "automation" => !AutomationToolsEnabled,
            "ask_user" => !ReadSwitch("askUserEnabled", true),
            "mcp" => !McpToolsEnabled,
            _ => false
        };
        var settings = controls.ChatSettings(id);
        var disabled = ChatToolGroups.DisabledGroups(settings);
        return ToolGroups(id, config, false, settings).Select(group =>
        {
            var tools = group.Entries.Select(t => new ChatTool(t.Name,
                t.Definition.Element.GetProperty("function").GetProperty("description").GetString() ?? "",
                ContextTokenEstimate.ToolTokens(t.Definition.Element, config.ApiModel))).ToArray();
            bool off = FeatureOff(group.Id);
            // SessionToolCatalog parity: switch_off wins over no_tools, and a linked group
            // follows its own feature switch inside enabledGroups.
            string? unavailable = off ? "switch_off" : tools.Length == 0 ? "no_tools" : null;
            bool catalogEnabled = group.Id switch
            {
                "web" => WebSearchEnabled && group.Enabled,
                "terminal" => ShellEnabled && group.Enabled,
                _ => !disabled.Contains(group.Id)
            };
            return new ChatToolGroup(group.Id, group.Label, group.Enabled && tools.Length > 0, tools,
                tools.Length == 0 && off, unavailable, catalogEnabled);
        }).ToArray();
    }

    internal AgentToolRegistry BuildTools(string conversationId, OpenAiChatConfiguration configuration, bool automation, IReadOnlySet<string>? denied = null)
    {
        var settings = controls.ChatSettings(conversationId);
        var registry = new AgentToolRegistry(ToolGroups(conversationId, configuration, automation, settings)
            .Where(g => g.Enabled && (g.Id is "web" or "terminal" || denied?.Contains(g.Id) != true)).SelectMany(g => g.Entries));
        bool On(string key) => settings[key]?.GetValue<bool>() ?? ReadSwitch(key, key == "shellEnabled");
        if (configuration.Protocol == ProviderProtocol.Gemini)
        {
            if (On("codeExecutionEnabled")) registry.Hosted.Add(new JsonObject { ["code_execution"] = new JsonObject() });
            if (On("googleSearchEnabled")) registry.Hosted.Add(new JsonObject { ["google_search"] = new JsonObject() });
        }
        if (configuration.ResponsesApi && configuration.UsesPersistentReasoning(controls.ChatThinking(settings)))
            registry.Hosted.Add(new JsonObject { ["type"] = "clock" });
        if (configuration.ResponsesApi && On("openAiWebSearchEnabled"))
            registry.Hosted.Add(new JsonObject { ["type"] = "web_search" });
        if (configuration.SupportsDeepSeekSearch && On("openAiWebSearchEnabled") &&
            controls.ChatThinking(settings) is { Enabled: true, Effort: not "none" })
            registry.Hosted.Add(new JsonObject { ["type"] = "deepseek_web_search" });
        return registry;
    }

    public const string DefaultTitlePrompt =
        "You are a title generator. Output only a short title in the same language as the conversation.";
    public bool AutoGenerateTitle => ReadSwitch("titleGenerationEnabled", true);
    public bool TitleNotifications => ReadSwitch("titleGenerationNotificationsEnabled", false);

    public string? TitleModel => TitleSetting(Settings.Read().Element, "titleGenerationModel");
    public string TitlePrompt => TitleSetting(Settings.Read().Element, "titleGenerationPrompt") ?? DefaultTitlePrompt;

    private static string? TitleSetting(JsonElement settings, string key) =>
        settings.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(entry.GetString()) ? entry.GetString() : null;

    public Task<bool> ToggleChatPinAsync(string id, bool expected) =>
        Host.OpenConversation(id).InvokeAsync(() => Store.TryTogglePin(id, expected, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private ChatTitleService? titles;
    private ChatTitleService Titles => LazyInitializer.EnsureInitialized(ref titles,
        () => new ChatTitleService(Host, Store, () => AutoGenerateTitle, SelectTitleModel, MeteredClient));

    private (OpenAiChatConfiguration Config, string System) SelectTitleModel(string? fallback)
    {
        var settings = Settings.Read().Element;
        var config = ReadChatModels(TitleSetting(settings, "titleGenerationModel") ?? fallback).Configuration
            ?? throw new InvalidOperationException("Select an available title model.");
        var system = TitleSetting(settings, "titleGenerationPrompt") ?? DefaultTitlePrompt;
        return (config, system);
    }

    internal static string InitialTitle(string text) => ChatTitleService.InitialTitle(text);

    public Task<bool> RenameChatAsync(StoredConversation conversation, string title, CancellationToken token = default,
        bool manual = true) => Titles.RenameChatAsync(conversation, title, token, manual);

    public Task<bool> GenerateChatTitleAsync(string id, CancellationToken token, bool automatic = false) =>
        Titles.GenerateChatTitleAsync(id, token, automatic);

    public static bool IsVisibleMessage(StoredMessage row) => DisplayMessages.IsVisibleMessage(row);
    internal static bool HasRoundReferences(StoredMessage row) => DisplayMessages.HasRoundReferences(row);

    public static StoredMessage ResolveDisplayMessage(DurableGraphSnapshot graph, StoredMessage row) =>
        DisplayMessages.ResolveDisplayMessage(graph, row);

    internal static string FormatShareText(string title, IEnumerable<StoredMessage> rows) =>
        ConversationShare.FormatShareText(title, rows);

    public string ShareConversation(string conversationId, string? assistantMessageId = null) =>
        ConversationShare.ShareConversation(Store.ReadSnapshot(conversationId)
            ?? throw new InvalidOperationException("Conversation is missing."), assistantMessageId);

    public UsageLedger Usage { get; }
    internal OpenAiChatClient MeteredClient() => new(http)
    {
        RecordUsage = (model, data) => Usage.Record(UsageStats.FromResponse(model, data, DateTimeOffset.UtcNow))
    };
}
