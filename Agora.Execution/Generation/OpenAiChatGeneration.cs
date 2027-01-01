using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// Context is rebuilt from one immutable graph for each dispatch, never from UI grouping.
public sealed class OpenAiChatGeneration(SqliteConversationStore store, OpenAiChatClient client)
{
    internal Func<ExecutionContext, OpenAiChatConfiguration, AgentToolRegistry?, Task>? ToolBoundaryPreparation { get; set; }
    private readonly IConversationSnapshots store = store ?? throw new ArgumentNullException(nameof(store));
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

    internal Task<ExecutionOutcome> ExecuteAutomationAsync(ExecutionContext context, OpenAiChatConfiguration configuration, AgentToolRegistry? tools) =>
        ExecuteAsync(context, configuration, tools);

    private async Task<ExecutionOutcome> ExecuteAsync(ExecutionContext context, OpenAiChatConfiguration configuration,
        AgentToolRegistry? tools)
    {
        var committedSegments = new JsonArray();
        ProviderTokenUsage? completedUsage = null;
        long? priorThoughtTimeMs = null;
        while (true)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var identity = context.Identity;
            var effect = new RunEffectIdentity(identity.ConversationId, identity.OwnerToken, identity.RunId, identity.Pass,
                "provider-" + identity.Pass);
            var admission = await context.DispatchAsync(new ConversationCommand.ProviderPassRequested(effect)).ConfigureAwait(false);
            RequireEffect<RunEffect.StartProviderPass>(admission, context);
            var imagePass = configuration.BeginImagePass(context);
            if (imagePass.PassTranscription is { } transcription) transcription.PriorSegments = committedSegments;
            JsonArray? refusedMessages = null;
            Task<OpenAiChatRequest> Compile(CancellationToken token) =>
                CompilePassAsync(identity.ConversationId, context.ModelMessageId, imagePass, tools, refusedMessages, token);

            // Refusals are protocol-only continuations of this pass. They never open a tool batch,
            // advance the durable pass, or drain queued guidance between requests.
            ProviderOutputAccumulator output;
            for (int round = 1; ; round++)
            {
                OpenAiChatRequest initial;
                try { initial = await Compile(context.CancellationToken).ConfigureAwait(false); }
                catch (InstructionStorageException)
                {
                    var failed = await context.DispatchAsync(new ConversationCommand.ProviderPassCompleted(effect, ProviderPassResult.Failed)).ConfigureAwait(false);
                    RequireEffect<RunEffect.ProviderPassAccepted>(failed, context);
                    var local = new ProviderOutputAccumulator(priorUsage: completedUsage, priorThoughtTimeMs: priorThoughtTimeMs)
                        { PriorSegments = committedSegments, Transcriptions = imagePass.PassTranscription?.Segments };
                    return new ExecutionOutcome(RunStatus.Failed, RunEndReason.ProviderError,
                        local.InstructionFailure(ToolStrings.Get(configuration.ErrorLanguage, "generation_error_instruction_storage")));
                }
                catch (Exception error) when (error is TranscriptionException or CompactCapacityException or IOException)
                {
                    output = new ProviderOutputAccumulator(priorUsage: completedUsage, priorThoughtTimeMs: priorThoughtTimeMs)
                        { PriorSegments = committedSegments, Transcriptions = imagePass.PassTranscription?.Segments };
                    var kind = error is IOException ? ProviderFailureKind.Api : ProviderFailureKind.Protocol;
                    output.Accept(new ProviderStreamEvent.Failed(new(kind, error.Message)));
                    break;
                }
                bool first = true;
                Task<OpenAiChatRequest> Recompile(CancellationToken token)
                {
                    if (first) { first = false; return Task.FromResult(initial); }
                    return Compile(token);
                }
                output = await worker.ReadPassAsync(context, initial, configuration.OutputTextProjection,
                    retry: true, recompile: Recompile, transcriptions: imagePass.PassTranscription?.Segments,
                    reauthorize: imagePass.AccountTransport?.ReauthorizeAsync, priorSegments: committedSegments,
                    priorUsage: completedUsage, priorThoughtTimeMs: priorThoughtTimeMs).ConfigureAwait(false);
                completedUsage = output.AggregateUsage;
                priorThoughtTimeMs = output.ThoughtTimeMs;
                if (!configuration.ToolsDisabled || tools is null || !output.Completed || output.Failure is not null || !output.HasTools) break;
                if (round >= MaxRefusedToolRounds || !AppendRefusal(refusedMessages ??= new(), output, configuration))
                {
                    output.Accept(new ProviderStreamEvent.Failed(new(ProviderFailureKind.Protocol, CompactToolRejected)));
                    break;
                }
            }
            var snapshot = output.Snapshot().Element;
            var hasText = snapshot.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString());
            var hasThought = snapshot.TryGetProperty("thoughts", out var thought) && !string.IsNullOrWhiteSpace(thought.GetString());
            if (output.Completed && !output.HasTools && !hasText && !output.HasHostedOutput && (configuration.ToolsDisabled || !hasThought))
                output.Accept(new ProviderStreamEvent.Failed(new(ProviderFailureKind.Protocol, "The Provider completed without output.")));
            var result = output.Failure is not null ? ProviderPassResult.Failed : output.HasTools
                ? ProviderPassResult.CompletedToolCalls : ProviderPassResult.CompletedText;
            var accepted = await context.DispatchAsync(new ConversationCommand.ProviderPassCompleted(effect, result)).ConfigureAwait(false);
            RequireEffect<RunEffect.ProviderPassAccepted>(accepted, context);
            if (output.Failure is not null || !output.Completed)
                return new ExecutionOutcome(RunStatus.Failed, RunEndReason.ProviderError, output.Snapshot());
            if (!output.HasTools)
            {
                var payload = output.Snapshot(success: true);
                if (configuration.CompactPlanJson is { } planJson)
                {
                    var summary = JsonNode.Parse(payload.Json)!.AsObject();
                    summary["planSnapshotJson"] = planJson;
                    payload = new JsonObjectPayload(summary.ToJsonString());
                }
                return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, payload);
            }
            if (tools is null || configuration.ToolsDisabled)
            {
                output.Accept(new ProviderStreamEvent.Failed(new(ProviderFailureKind.Protocol, "Tool execution is not installed.")));
                return new ExecutionOutcome(RunStatus.Failed, RunEndReason.ProviderError, output.Snapshot());
            }
            committedSegments = await ExecuteToolRoundAsync(context, configuration, tools, effect, output,
                committedSegments).ConfigureAwait(false);
            // Tool rows are durable before Compact/FIFO evaluation. The next pass still owns Stop.
            if (ToolBoundaryPreparation is { } prepare)
                await prepare(context, configuration, tools).ConfigureAwait(false);
        }
    }

    private async Task<OpenAiChatRequest> CompilePassAsync(string conversationId, string modelMessageId, OpenAiChatConfiguration imagePass,
        AgentToolRegistry? tools, JsonArray? refusedMessages, CancellationToken token)
    {
        var graph = store.ReadSnapshot(conversationId) ?? throw new InvalidDataException("Generation graph is missing.");
        var model = graph.Messages.Single(m => m.Id == modelMessageId);
        var contextParentId = graph.Messages.Any(m => m.ParentId == model.Id && m.RunId == model.RunId &&
            m.Id.StartsWith("tool_", StringComparison.Ordinal)) ? model.Id : model.ParentId!;
        var payload = await OpenAiChatContext.CompileBodyAsync(graph, contextParentId, imagePass, token,
            tools?.PricingDefinitions(imagePass), refusedMessages).ConfigureAwait(false);
        if (tools is not null)
        {
            var definitions = !tools.Entries.Any() ? new JsonArray() : imagePass.Protocol switch
            {
                ProviderProtocol.OpenAiResponses => OpenAiResponsesRequest.CompileTools(tools.Definitions()),
                ProviderProtocol.Anthropic => AnthropicRequest.CompileTools(tools.Definitions()),
                ProviderProtocol.Gemini => GeminiRequest.CompileTools(tools.Definitions()),
                _ => tools.Definitions()
            };
            foreach (var hosted in tools.Hosted)
            {
                if (imagePass.ToolsDisabled) break; // Hosted tools could execute at the provider.
                if (hosted?["type"]?.GetValue<string>() == "deepseek_web_search" && definitions.Count != 0 &&
                    (payload["thinking"] as JsonObject)?["type"]?.GetValue<string>() != "enabled") continue;
                definitions.Add(hosted?.DeepClone());
            }
            if (definitions.Count != 0) payload["tools"] = definitions;
            else payload.Remove("tools");
        }
        return await OpenAiChatContext.FinalizeRequestAsync(imagePass, payload, conversationId, token).ConfigureAwait(false);
    }

    private static async Task<JsonArray> ExecuteToolRoundAsync(ExecutionContext context,
        OpenAiChatConfiguration configuration, AgentToolRegistry tools, RunEffectIdentity effect,
        ProviderOutputAccumulator output, JsonArray committedSegments)
    {
        var batch = RequireEffect<RunEffect.ExecuteToolBatch>(
            await context.DispatchAsync(new ConversationCommand.ToolBatchRequested(effect)).ConfigureAwait(false), context);
        var toolId = "tool_" + Guid.NewGuid().ToString("N");
        var rows = new List<StoredMessage>();
        var acknowledgements = new HashSet<ShellAcknowledgement>();
        foreach (var call in output.ReadyTools)
        {
            async Task Progress(string? text, int? percent, string? target)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (target is not null) output.ToolTarget(call.StreamKey, target);
                if (text is not null) output.ToolProgress(call.StreamKey, text, percent);
                if (!await context.CheckpointAsync(StoredMessageStatus.ToolCalling, output.Snapshot()).ConfigureAwait(false))
                    throw new OperationCanceledException("Tool progress lost its execution owner.", context.CancellationToken);
            }
            var value = await tools.ExecuteAsync(call, context.CancellationToken, batch.Identity, Progress).ConfigureAwait(false);
            context.CancellationToken.ThrowIfCancellationRequested();
            using var artifacts = new ToolImageBatch();
            value = await artifacts.PrepareAsync(value, configuration, call.Name is "image_generate" or "generate_image",
                context.CancellationToken).ConfigureAwait(false);
            output.CompleteTool(call.StreamKey, value, artifacts.Metadata);
            if (!await context.CheckpointAsync(StoredMessageStatus.ToolCalling, output.Snapshot()).ConfigureAwait(false))
                throw new OperationCanceledException("Tool output lost its execution owner.", context.CancellationToken);
            artifacts.Accept();
            if (value.ShellReceipt is { } receipt) acknowledgements.Add(receipt);
            var payload = new JsonObject { ["text"] = "", ["segments"] = new JsonArray(new JsonObject
            {
                ["type"] = "tool", ["toolCallId"] = call.Id, ["toolName"] = call.Name, ["toolRoundId"] = toolId,
                ["toolResult"] = ShellToolText.Render(call.Name, call.Arguments, value.Content), ["toolState"] = value.IsError ? "failed" : "succeeded"
            }) };
            rows.Add(new StoredMessage("result_" + Guid.NewGuid().ToString("N"), effect.ConversationId, toolId,
                effect.RunId, 0, StoredMessageRole.User, StoredMessageStatus.Success,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload: new JsonObjectPayload(payload.ToJsonString())));
        }
        var roundPayload = output.PassSnapshot();
        var nextCommitted = AppendCommittedRound(committedSegments, roundPayload, toolId);
        var aggregate = new JsonObject
        {
            ["text"] = "",
            ["thoughts"] = "",
            ["retryAttempt"] = 0,
            ["retryMaximum"] = 0,
            ["segments"] = nextCommitted.DeepClone(),
            ["responseItems"] = new JsonArray(),
            ["anthropicBlocks"] = new JsonArray(),
            ["geminiParts"] = new JsonArray(),
            ["deepSeekCalls"] = null,
            ["deepSeekThought"] = ""
        };
        if (output.AggregateUsage is { } aggregateUsage) aggregateUsage.ApplyTo(aggregate);
        if (output.ThoughtTimeMs is { } aggregateThoughtTime) aggregate["thoughtTimeMs"] = aggregateThoughtTime;
        var aggregatePatch = new JsonObjectPayload(aggregate.ToJsonString());
        var commit = RequireEffect<RunEffect.CommitToolRound>(
            await context.DispatchAsync(new ConversationCommand.ToolBatchCompleted(batch.Identity)).ConfigureAwait(false), context);
        if (!await context.ContinueToolsAsync(commit.Identity, toolId, roundPayload, aggregatePatch, rows).ConfigureAwait(false))
            throw new OperationCanceledException("Tool continuation lost its execution owner.", context.CancellationToken);
        // Acknowledge only after the full structured result crossed the durable tool boundary.
        if (acknowledgements.Count > 0)
            await Task.WhenAll(acknowledgements.Select(a => a.SendAsync(context.CancellationToken))).ConfigureAwait(false);
        return nextCommitted;
    }

    private const int MaxRefusedToolRounds = 4;
    private const string CompactToolRejected = "Tool calls are disabled while the conversation is being compacted. " +
        "This call was not executed. Do not call tools; write the summary now.";
    private static bool AppendRefusal(JsonArray messages, ProviderOutputAccumulator output, OpenAiChatConfiguration configuration)
    {
        var calls = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in output.ReadyTools)
        {
            if (string.IsNullOrWhiteSpace(call.Id) || !ids.Add(call.Id) || string.IsNullOrWhiteSpace(call.Name)) return false;
            calls.Add(new JsonObject { ["id"] = call.Id, ["type"] = "function", ["function"] = new JsonObject
                { ["name"] = call.Name, ["arguments"] = call.Arguments } });
        }
        if (calls.Count == 0) return false;
        var pass = output.PassSnapshot().Element;
        var assistant = new JsonObject { ["role"] = "assistant", ["content"] = pass.GetProperty("text").GetString(), ["tool_calls"] = calls };
        OpenAiChatContext.AttachProtocolHistory(assistant, pass, configuration);
        messages.Add(assistant);
        foreach (var call in output.ReadyTools)
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call.Id, ["content"] = CompactToolRejected });
        return true;
    }

    private static JsonArray AppendCommittedRound(JsonArray prior, JsonObjectPayload roundPayload, string toolRoundId)
    {
        var result = new JsonArray();
        foreach (var item in prior) result.Add(item?.DeepClone());
        if (JsonNode.Parse(roundPayload.Json)?["segments"] is JsonArray roundSegments)
        {
            foreach (var item in roundSegments.OfType<JsonObject>())
            {
                if (item["type"]?.GetValue<string>() == "tool")
                {
                    var stub = new JsonObject { ["type"] = "tool", ["toolRoundId"] = toolRoundId };
                    foreach (var field in new[] { "toolCallId", "toolName", "toolDisplayName", "toolTarget", "toolState", "durationMs" })
                        if (item[field] is { } value) stub[field] = value.DeepClone();
                    result.Add(stub);
                }
                else result.Add(item.DeepClone());
            }
        }
        return result;
    }

    private static T RequireEffect<T>(Transition transition, ExecutionContext context) where T : RunEffect
    {
        var effect = transition.Effects.OfType<T>().SingleOrDefault();
        if (effect is not null) return effect;
        context.CancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Generation lifecycle effect was rejected.");
    }
}
