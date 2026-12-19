using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// One pass projects Provider events into the same durable row used by Stop and recovery.
public sealed class OpenAiChatWorker(OpenAiChatClient client)
{
    private readonly OpenAiChatClient client = client ?? throw new ArgumentNullException(nameof(client));

    internal async Task<ProviderOutputAccumulator> ReadPassAsync(ExecutionContext context, OpenAiChatRequest request,
        Func<string, string>? textProjection = null, bool retry = false,
        Func<CancellationToken, Task<OpenAiChatRequest>>? recompile = null, JsonArray? transcriptions = null,
        Func<CancellationToken, Task<bool>>? reauthorize = null, JsonArray? priorSegments = null)
    {
        var output = new ProviderOutputAccumulator(textProjection, request.ResponsesApi ? request.Endpoint.AbsoluteUri : null,
            request.ResponsesApi ? request.Payload.GetProperty("model").GetString() : null,
            request.Protocol == ProviderProtocol.Anthropic ? request.Endpoint.AbsoluteUri : null,
            request.Protocol == ProviderProtocol.Anthropic ? request.Payload.GetProperty("model").GetString() : null,
            request.Protocol == ProviderProtocol.Gemini ? request.Endpoint.AbsoluteUri : null,
            request.Protocol == ProviderProtocol.Gemini ? request.Payload.GetProperty("model").GetString() : null);
        output.PriorSegments = priorSegments;
        output.Transcriptions = transcriptions;
        if (request.HasDeepSeekSearch) output.DeepSeekEndpoint = request.Endpoint.AbsoluteUri;
        var events = retry ? client.StreamWithRetryAsync(recompile ?? (_ => Task.FromResult(request)), context.CancellationToken, reauthorize: reauthorize)
            : client.StreamAsync(request, context.CancellationToken);
        bool hideSummary = request.ResponsesApi && request.Payload.TryGetProperty("reasoning", out var reasoning) &&
            reasoning.TryGetProperty("effort", out var effort) && effort.GetString() == "none";
        await foreach (var item in events.ConfigureAwait(false))
        {
            if (hideSummary && item is ProviderStreamEvent.ThoughtDelta) continue;
            output.Accept(item);
            if (item is ProviderStreamEvent.Completed or ProviderStreamEvent.Failed) continue;
            if (!await context.CheckpointAsync(output.Status, output.Snapshot()).ConfigureAwait(false))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The Provider pass lost its checkpoint owner.");
            }
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        return output;
    }

    public async Task<ExecutionOutcome> RunAsync(ExecutionContext context, OpenAiChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        var output = await ReadPassAsync(context, request).ConfigureAwait(false);
        if (output.HasTools && output.Failure is null)
            output.Accept(new ProviderStreamEvent.Failed(new(ProviderFailureKind.Protocol,
                "Tool execution is not installed for this Provider worker.")));
        if (!output.Completed && output.Failure is null)
            output.Accept(new ProviderStreamEvent.Failed(new(ProviderFailureKind.Protocol,
                "The Provider pass ended without completion.")));
        return new ExecutionOutcome(output.Failure is null ? RunStatus.Completed : RunStatus.Failed,
            output.Failure is null ? RunEndReason.ModelCompleted : RunEndReason.ProviderError, output.Snapshot());
    }
}

internal sealed class ProviderOutputAccumulator(Func<string, string>? textProjection = null, string? responseEndpoint = null, string? responseModel = null,
    string? anthropicEndpoint = null, string? anthropicModel = null, string? geminiEndpoint = null, string? geminiModel = null)
{
    private readonly StringBuilder text = new();
    private readonly StringBuilder thoughts = new();
    private readonly JsonArray segments = [];
    private readonly Dictionary<string, JsonObject> tools = new(StringComparer.Ordinal);
    private readonly JsonArray responseItems = [];
    private readonly Dictionary<string, JsonObject> hosted = new(StringComparer.Ordinal);
    private readonly JsonObject counters = [];
    private JsonElement? metadata;
    private int retryAttempt;
    internal string? DeepSeekEndpoint { get; set; }
    internal JsonArray? PriorSegments { get; set; }
    internal JsonArray? Transcriptions { get; set; }
    public bool Completed { get; private set; }
    public bool HasHostedOutput => hosted.Count != 0;
    public bool HasTools => tools.Count != 0;
    public IReadOnlyList<ProviderToolCall> ReadyTools { get; private set; } = [];
    public ProviderFailure? Failure { get; private set; }
    public StoredMessageStatus Status { get; private set; } = StoredMessageStatus.Thinking;

    public void Accept(ProviderStreamEvent item)
    {
        switch (item)
        {
            case ProviderStreamEvent.Retrying value:
                retryAttempt = value.Attempt;
                text.Clear();
                thoughts.Clear();
                segments.Clear();
                responseItems.Clear();
                Status = StoredMessageStatus.Sending;
                counters.Clear();
                metadata = null;
                break;
            case ProviderStreamEvent.Metadata value:
                retryAttempt = 0;
                metadata = value.Data;
                break;
            case ProviderStreamEvent.TextDelta value:
                text.Append(value.Text);
                Append("answer", value.Text);
                Status = StoredMessageStatus.Thinking;
                break;
            case ProviderStreamEvent.ThoughtDelta value:
                thoughts.Append(value.Text);
                Append("thought", value.Text);
                Status = StoredMessageStatus.Thinking;
                break;
            case ProviderStreamEvent.ToolCallUpdate value:
                UpdateTool(value.Call);
                break;
            case ProviderStreamEvent.ToolCallsReady value:
                ReadyTools = value.Calls;
                foreach (var call in value.Calls) UpdateTool(call);
                break;
            case ProviderStreamEvent.ProtocolItem value:
                responseItems.Add(JsonNode.Parse(value.Data.GetRawText()));
                break;
            case ProviderStreamEvent.HostedTool value:
                var id = value.Data.GetProperty("id").GetString()!;
                if (!hosted.TryGetValue(id, out var hostedSegment))
                {
                    hostedSegment = new JsonObject { ["type"] = "hosted_tool", ["toolName"] = DeepSeekEndpoint != null ?
                        "deepseek_search" : geminiEndpoint is not null ?
                        (id.StartsWith("gemini_code", StringComparison.Ordinal) ? "gemini_code_execution" : "gemini_google_search") : "openai_search", ["streamKey"] = id };
                    hosted.Add(id, hostedSegment);
                    segments.Add(hostedSegment);
                }
                if (DeepSeekEndpoint != null && value.Data.TryGetProperty("arguments", out var args))
                    hostedSegment["toolArgs"] = args.GetRawText();
                hostedSegment["content"] = value.Data.GetRawText();
                hostedSegment["toolState"] = value.Data.TryGetProperty("status", out var state) ? state.GetString() : "in_progress";
                break;
            case ProviderStreamEvent.Usage value:
                ReadUsage(value.Data);
                break;
            case ProviderStreamEvent.Completed:
                retryAttempt = 0;
                Completed = true;
                break;
            case ProviderStreamEvent.Failed value:
                retryAttempt = 0;
                Failure = value.Failure;
                segments.Add(new JsonObject { ["type"] = "error", ["content"] = value.Failure.Message,
                    ["errorCode"] = "provider_" + value.Failure.Kind.ToString().ToLowerInvariant() });
                break;
        }
    }

    private void Append(string type, string delta)
    {
        if (segments.LastOrDefault() is JsonObject previous && previous["type"]?.GetValue<string>() == type)
            previous["content"] = previous["content"]!.GetValue<string>() + delta;
        else segments.Add(new JsonObject { ["type"] = type, ["content"] = delta });
        if (metadata.HasValue && segments[^1] is JsonObject segment)
            segment["providerMetadata"] = JsonNode.Parse(metadata.Value.GetRawText());
    }

    private void UpdateTool(ProviderToolCall call)
    {
        if (!tools.TryGetValue(call.StreamKey, out var segment))
        {
            segment = new JsonObject { ["type"] = "tool", ["content"] = "", ["streamKey"] = call.StreamKey };
            tools.Add(call.StreamKey, segment);
            segments.Add(segment);
        }
        segment["toolCallId"] = call.Id;
        segment["toolName"] = call.Name;
        segment["toolArgs"] = call.Arguments;
        segment["toolState"] = "calling";
        segment["providerMetadata"] = JsonNode.Parse(call.Metadata.GetRawText());
        Status = StoredMessageStatus.ToolCalling;
    }

    public void ToolProgress(string streamKey, string text, int? percent)
    {
        if (!tools.TryGetValue(streamKey, out var segment)) return;
        segment["toolState"] = "running";
        segment["content"] = text;
        if (percent.HasValue) segment["toolProgressPercent"] = Math.Clamp(percent.Value, 0, 100);
    }

    public void CompleteTool(string streamKey, AgentToolResult result, JsonArray? images = null)
    {
        if (tools.TryGetValue(streamKey, out var segment))
        {
            segment.Remove("toolProgressPercent");
            segment["content"] = "";
            segment["toolState"] = result.IsError ? "failed" : "succeeded";
            segment["toolResult"] = result.Content;
            if (result.ToolDisplayName != null) segment["toolDisplayName"] = result.ToolDisplayName;
            if (result.ToolTarget != null) segment["toolTarget"] = result.ToolTarget;
            if (images is { Count: > 0 }) segment["toolImages"] = images;
        }
    }

    private void ReadUsage(JsonElement usage)
    {
        Copy(usage, "prompt_tokens", "inputTokenCount");
        Copy(usage, "completion_tokens", "outputTokenCount");
        Copy(usage, "total_tokens", "tokenCount");
        if (usage.TryGetProperty("prompt_tokens_details", out var prompt) && prompt.ValueKind == JsonValueKind.Object)
            Copy(prompt, "cached_tokens", "cachedInputTokenCount");
        if (usage.TryGetProperty("prompt_tokens_details", out var cache) && cache.ValueKind == JsonValueKind.Object)
            Copy(cache, "cache_creation_tokens", "cacheWriteInputTokenCount");
        if (usage.TryGetProperty("completion_tokens_details", out var completion) && completion.ValueKind == JsonValueKind.Object)
            Copy(completion, "reasoning_tokens", "reasoningTokenCount");
    }

    private void Copy(JsonElement source, string sourceName, string targetName)
    {
        if (source.TryGetProperty(sourceName, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var count) && count >= 0) counters[targetName] = count;
    }

    public JsonObjectPayload PassSnapshot() => Snapshot(includePrior: false);

    public JsonObjectPayload Snapshot(bool includePrior = true)
    {
        var result = new JsonObject { ["text"] = textProjection?.Invoke(text.ToString()) ?? text.ToString(), ["thoughts"] = thoughts.ToString(),
            ["retryAttempt"] = retryAttempt, ["segments"] = segments.DeepClone() };
        if (Transcriptions is { Count: > 0 })
        {
            var all = result["segments"]!.AsArray();
            for (int i = Transcriptions.Count - 1; i >= 0; i--) all.Insert(0, Transcriptions[i]?.DeepClone());
        }
        if (textProjection is not null)
        {
            var transformed = new JsonArray();
            foreach (var segment in segments.OfType<JsonObject>())
                if (segment["type"]?.GetValue<string>() != "answer") transformed.Add(segment.DeepClone());
            if (result["text"]!.GetValue<string>().Length != 0)
                transformed.Add(new JsonObject { ["type"] = "answer", ["content"] = result["text"]!.GetValue<string>() });
            result["segments"] = transformed;
        }
        if (textProjection is not null && Failure is not null)
        {
            result["text"] = "";
            result["thoughts"] = "";
            result["segments"] = new JsonArray(segments.OfType<JsonObject>()
                .Where(segment => segment["type"]?.GetValue<string>() == "error").Select(segment => segment.DeepClone()).ToArray());
        }
        if (includePrior && PriorSegments is { Count: > 0 })
        {
            var all = result["segments"]!.AsArray();
            for (int i = PriorSegments.Count - 1; i >= 0; i--) all.Insert(0, PriorSegments[i]?.DeepClone());
        }
        if (DeepSeekEndpoint != null)
        {
            result["deepSeekEndpoint"] = DeepSeekEndpoint;
            result["deepSeekModel"] = "deepseek-flash";
            foreach (var item in responseItems.OfType<JsonObject>())
            {
                if (item["server_tool_calls"] is JsonArray actions)
                {
                    result["deepSeekCalls"] = actions.DeepClone();
                    result["deepSeekThought"] = item["reasoning_content"]?.DeepClone();
                }
            }
            var citations = new JsonArray();
            foreach (var updates in responseItems.OfType<JsonObject>().Select(item => item["citations"]).OfType<JsonArray>())
                foreach (var update in updates) citations.Add(update?.DeepClone());
            if (citations.Count > 0) AnswerCitations.WriteSegments(result, citations);
            result["deepSeekThought"] ??= thoughts.ToString();
        }
        if (responseEndpoint is not null)
        {
            result["responseItems"] = responseItems.DeepClone();
            result["responseEndpoint"] = responseEndpoint;
            result["responseModel"] = responseModel;
        }
        if (anthropicEndpoint is not null)
        {
            result["anthropicBlocks"] = responseItems.DeepClone();
            result["anthropicEndpoint"] = anthropicEndpoint;
            result["anthropicModel"] = anthropicModel;
        }
        if (geminiEndpoint is not null)
        {
            result["geminiParts"] = responseItems.DeepClone();
            result["geminiEndpoint"] = geminiEndpoint;
            result["geminiModel"] = geminiModel;
        }
        foreach (var counter in counters) result[counter.Key] = counter.Value?.DeepClone();
        if (Failure is not null)
        {
            result["errorCode"] = "provider_" + Failure.Kind.ToString().ToLowerInvariant();
            result["statusDetail"] = Failure.Message;
        }
        return new JsonObjectPayload(result.ToJsonString());
    }
}
