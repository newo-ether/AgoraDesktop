using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class AutomationGeneration(OpenAiChatGeneration generation,
    Func<string, JsonObjectPayload, OpenAiChatConfiguration, string?, DirectSendRequest> buildRequest,
    Func<OpenAiChatConfiguration, string?, string?, OpenAiChatConfiguration> instructionsFor,
    Func<string, OpenAiChatConfiguration, ConversationLoop?, AgentToolRegistry> tools)
{
    internal Task<ExecutionRun?> ExecuteTaskAsync(RuntimeHost host, string conversation, ScheduledAgentTask task,
        OpenAiChatConfiguration configuration, CancellationToken token)
    {
        var selected = configuration.WithSystemPrompt(_ => ValueTask.FromResult<string?>(task.SystemPrompt));
        var request = BuildAutomationRequest(conversation, task.Prompt, selected, "task", task.Id);
        var instructions = task.SystemPromptId is null && task.SystemPrompt.Length > 0
            ? instructionsFor(selected, null, null)
            : instructionsFor(selected, conversation, task.SystemPromptId);
        return generation.SendAsync(host.OpenConversation(conversation), request, instructions,
            token, tools(conversation, selected, null));
    }

    internal ExecutionRun? ExecuteLoop(ConversationRuntime session, ConversationLoop loop,
        OpenAiChatConfiguration configuration, CancellationToken token)
    {
        var request = BuildAutomationRequest(loop.ConversationId, loop.Prompt, configuration, "loop");
        return session.StartAutomation(request, context => generation.ExecuteAutomationAsync(context,
            instructionsFor(configuration, loop.ConversationId, null), tools(loop.ConversationId, configuration, loop)), token);
    }

    private DirectSendRequest BuildAutomationRequest(string conversation, string prompt, OpenAiChatConfiguration configuration,
        string requestKind, string? taskId = null)
    {
        // Android TaskExecutionEngine: an automation prompt carries the source its run kind stamps.
        var payload = new JsonObject { ["text"] = prompt };
        if (MessageSource.Encode(MessageSource.ForAutomationRequestKind(requestKind)) is { } source)
            payload["source"] = source;
        var ordinary = buildRequest(conversation, new JsonObjectPayload(payload.ToJsonString()), configuration, taskId);
        return new DirectSendRequest(conversation, ordinary.Input, configuration.Model, ordinary.ParentMessageId,
            ordinary.ParentRunId, ordinary.NewConversation, ordinary.ConversationModelId, touchConversation: false,
            expectedSelections: ordinary.ExpectedSelections);
    }
}
