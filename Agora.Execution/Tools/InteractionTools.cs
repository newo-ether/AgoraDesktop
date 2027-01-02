using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class InteractionTools(ConversationPlanTools plan, ChatControls controls, SubagentToolSet agents,
    Func<AutomationExecution> scheduler, AskUserController questions, McpServerCatalog mcp,
    ChatToolPolicy policy, Func<string, JsonObjectPayload, OpenAiChatConfiguration, Task<SendReceipt>> send)
{
    internal bool AgentsEnabled => agents.Policy.SubagentsEnabled;
    internal bool McpEnabled => mcp.Enabled;

    internal IEnumerable<AgentTool> Plan(string id) => plan.Definitions(id);
    internal IEnumerable<AgentTool> Agents(string id) => agents.Definitions(id);
    internal IEnumerable<AgentTool> Automation(string id, OpenAiChatConfiguration config, ConversationLoop? claim) =>
        scheduler().Definitions(id, config, () => policy.AutomationToolsEnabled &&
            !ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("automation"), claim);
    internal IEnumerable<AgentTool> Mcp(string id) =>
        new McpToolDiscovery(mcp, () => !ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("mcp"))
            .Definitions();

    internal AgentTool Question(string id, OpenAiChatConfiguration config, bool automation) =>
        questions.Tool(id, async source =>
        {
            // Android DeferredAnswer: the readable text rides with its structured source.
            var payload = new JsonObjectPayload(new JsonObject { ["text"] = source.AskUserReadableText(),
                ["source"] = MessageSource.Encode(source) }.ToJsonString());
            var receipt = await send(id, payload, config).ConfigureAwait(false);
            if (receipt.Run is null && !receipt.Queued) throw new InvalidOperationException("Question answer was not accepted.");
        }, () => policy.ReadSwitch("askUserEnabled", true), () => TimeSpan.FromMinutes(policy.QuestionTimeoutMinutes), automation);
}
