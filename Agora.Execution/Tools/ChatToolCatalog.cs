using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ChatTool(string Name, string Description, int Tokens);
public sealed record ChatToolGroup(string Id, string Label, bool Enabled, IReadOnlyList<ChatTool> Tools,
    bool FeatureOff = false, string? Unavailable = null, bool CatalogEnabled = false);

internal sealed class ChatToolCatalog(ChatControls controls, ChatToolPolicy policy, PromptLibrary library,
    ConversationHistoryTools history, WebSearchTools web, ShellToolSet shellTools, ImageTools imageTools,
    InteractionTools interaction)
{
    internal AgentToolRegistry Tools(string id, OpenAiChatConfiguration configuration) =>
        BuildTools(id, configuration, false);

    internal AgentToolRegistry ScheduledTools(string id, OpenAiChatConfiguration config, ConversationLoop? claim) =>
        BuildTools(id, config, automation: true, claim: claim);

    private sealed record Group(string Id, string Label, bool Enabled, AgentTool[] Entries);

    private IEnumerable<Group> ToolGroups(string id, OpenAiChatConfiguration config, bool automation,
        JsonObject settings, ConversationLoop? claim = null)
    {
        var disabled = ChatToolGroups.DisabledGroups(settings);
        var memory = new List<AgentTool>();
        if (policy.ReadSwitch("accessSavedMemories", true)) memory.AddRange(InstructionTools.Saved(library.Memories, "memory", () => policy.ReadSwitch("accessSavedMemories", true)));
        if (policy.ReadSwitch("accessActiveMemory", true)) memory.AddRange(InstructionTools.Active(library.ActiveMemory, () => policy.ReadSwitch("accessActiveMemory", true)));
        yield return new("memory", "Memory", !disabled.Contains("memory"), [.. memory]);
        yield return new("skills", "Skills", !disabled.Contains("skills"),
            [.. InstructionTools.Saved(library.Skills, "skill", () => library.SkillReadEnabled, () => library.SkillModifyEnabled)]);
        if (!policy.IsAgent(id))
            yield return new(ChatToolGroups.HistoryGroup, "Conversation Search", !disabled.Contains(ChatToolGroups.HistoryGroup),
                policy.AccessPastConversations ? [.. history.ForCaller(id)] : []);
        yield return new("web", "Web Search", controls.WebSearchEnabled && (settings["webSearchEnabled"]?.GetValue<bool>() ?? true),
            controls.WebSearchEnabled ? [.. web.Definitions(id)] : []);
        yield return new("terminal", "Shell", settings["shellEnabled"]?.GetValue<bool>() ?? true,
            controls.ShellEnabled ? [.. shellTools.Definitions(id, automation).Entries] : []);
        yield return new("image", "Image Generation", !disabled.Contains("image"), [.. imageTools.Definitions(id)]);
        yield return new("todo", "Plan", !disabled.Contains("todo"), [.. interaction.Plan(id)]);
        if (!automation && !policy.IsAgent(id))
            yield return new("subagent", "Subagents", !disabled.Contains("subagent"), interaction.AgentsEnabled ? [.. interaction.Agents(id)] : []);
        if ((!automation || claim?.ConversationId == id) && !policy.IsAgent(id))
            yield return new("automation", "Automation", !disabled.Contains("automation"),
                policy.AutomationToolsEnabled ? [.. interaction.Automation(id, config, claim)] : []);
        yield return new("ask_user", "Interaction", !disabled.Contains("ask_user"), policy.ReadSwitch("askUserEnabled", true)
            ? [interaction.Question(id, config, automation)] : []);
        yield return new("mcp", "MCP", !disabled.Contains("mcp"), [.. interaction.Mcp(id)]);
    }

    public ChatToolGroup[] ChatTools(string id, OpenAiChatConfiguration config)
    {
        // A disabled feature has no switch in the sheet. An available group that was
        // turned off just for this chat keeps its switch so it can be turned back on.
        bool FeatureOff(string key) => key switch
        {
            "memory" => !policy.ReadSwitch("accessSavedMemories", true) && !policy.ReadSwitch("accessActiveMemory", true),
            "skills" => !library.SkillReadEnabled && !library.SkillModifyEnabled,
            ChatToolGroups.HistoryGroup => !policy.AccessPastConversations,
            "web" => !controls.WebSearchEnabled,
            "terminal" => !controls.ShellEnabled,
            "image" => !policy.ReadSwitch("imageGenEnabled", false),
            "todo" => !policy.TodoEnabled && !policy.GoalEnabled,
            "subagent" => !interaction.AgentsEnabled,
            "automation" => !policy.AutomationToolsEnabled,
            "ask_user" => !policy.ReadSwitch("askUserEnabled", true),
            "mcp" => !interaction.McpEnabled,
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
                "web" => controls.WebSearchEnabled && group.Enabled,
                "terminal" => controls.ShellEnabled && group.Enabled,
                _ => !disabled.Contains(group.Id)
            };
            return new ChatToolGroup(group.Id, group.Label, group.Enabled && tools.Length > 0, tools,
                tools.Length == 0 && off, unavailable, catalogEnabled);
        }).ToArray();
    }

    internal AgentToolRegistry BuildTools(string conversationId, OpenAiChatConfiguration configuration, bool automation, IReadOnlySet<string>? denied = null, ConversationLoop? claim = null)
    {
        var settings = controls.ChatSettings(conversationId);
        var registry = new AgentToolRegistry(ToolGroups(conversationId, configuration, automation, settings, claim)
            .Where(g => g.Enabled && (g.Id is "web" or "terminal" || denied?.Contains(g.Id) != true)).SelectMany(g => g.Entries));
        bool On(string key) => settings[key]?.GetValue<bool>() ?? policy.ReadSwitch(key, key == "shellEnabled");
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
}
