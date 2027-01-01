using System.Diagnostics;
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
    // The visible streaming cadence publishes the in-memory snapshot to the display.
    internal const int StreamingPublishIntervalMs = 50;
    // Durable checkpoints run on a slower cadence; terminal settlement always writes the final snapshot.
    internal const int StreamingPersistIntervalMs = 1000;
    private readonly OpenAiChatClient client = client ?? throw new ArgumentNullException(nameof(client));

    internal async Task<ProviderOutputAccumulator> ReadPassAsync(ExecutionContext context, OpenAiChatRequest request,
        Func<string, bool, string>? textProjection = null, bool retry = false,
        Func<CancellationToken, Task<OpenAiChatRequest>>? recompile = null, JsonArray? transcriptions = null,
        Func<CancellationToken, Task<bool>>? reauthorize = null, JsonArray? priorSegments = null,
        ProviderTokenUsage? priorUsage = null, long? priorThoughtTimeMs = null)
    {
        var output = new ProviderOutputAccumulator(textProjection, request.ResponsesApi ? request.Endpoint.AbsoluteUri : null,
            request.ResponsesApi ? request.Payload.GetProperty("model").GetString() : null,
            request.Protocol == ProviderProtocol.Anthropic ? request.Endpoint.AbsoluteUri : null,
            request.Protocol == ProviderProtocol.Anthropic ? request.Payload.GetProperty("model").GetString() : null,
            request.Protocol == ProviderProtocol.Gemini ? request.Endpoint.AbsoluteUri : null,
            request.Protocol == ProviderProtocol.Gemini ? request.Payload.GetProperty("model").GetString() : null,
            priorUsage, priorThoughtTimeMs);
        output.PriorSegments = priorSegments;
        output.Transcriptions = transcriptions;
        if (request.HasDeepSeekSearch) output.DeepSeekEndpoint = request.Endpoint.AbsoluteUri;
        var events = retry ? client.StreamWithRetryAsync(recompile ?? (_ => Task.FromResult(request)), context.CancellationToken, reauthorize: reauthorize)
            : client.StreamAsync(request, context.CancellationToken);
        bool hideSummary = request.ResponsesApi && request.Payload.TryGetProperty("reasoning", out var reasoning) &&
            reasoning.TryGetProperty("effort", out var effort) && effort.GetString() == "none";
        bool published = false;
        bool persisted = false;
        bool dirty = false;
        long lastPublishAt = 0;
        long lastPersistAt = 0;
        async Task PublishAsync()
        {
            published = true;
            lastPublishAt = Environment.TickCount64;
            if (!await context.PublishStreamingAsync(output.Status, output.Snapshot()).ConfigureAwait(false))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The Provider pass lost its checkpoint owner.");
            }
        }
        async Task PersistAsync()
        {
            persisted = true;
            dirty = false;
            lastPersistAt = Environment.TickCount64;
            if (!await context.CheckpointAsync(output.Status, output.Snapshot()).ConfigureAwait(false))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The Provider pass lost its checkpoint owner.");
            }
        }
        async Task FlushAsync()
        {
            if (!published || Environment.TickCount64 - lastPublishAt >= StreamingPublishIntervalMs)
                await PublishAsync().ConfigureAwait(false);
            if (!persisted || Environment.TickCount64 - lastPersistAt >= StreamingPersistIntervalMs)
                await PersistAsync().ConfigureAwait(false);
        }
        await using var enumerator = events.GetAsyncEnumerator(context.CancellationToken);
        Task<bool>? next = null;
        while (true)
        {
            next ??= enumerator.MoveNextAsync().AsTask();
            // A throttled streaming event still owes a display update and a durable
            // checkpoint once their windows open, even when the Provider goes quiet
            // afterwards. Wait for the earlier window or the next event, then snapshot
            // on this loop so checkpoint order matches stream order.
            if (dirty)
            {
                long now = Environment.TickCount64;
                long due = Math.Min(published ? lastPublishAt + StreamingPublishIntervalMs : now,
                    persisted ? lastPersistAt + StreamingPersistIntervalMs : now);
                long remaining = due - now;
                if (remaining <= 0) await FlushAsync().ConfigureAwait(false);
                else if (await Task.WhenAny(next, Task.Delay((int)remaining)).ConfigureAwait(false) != next)
                {
                    await FlushAsync().ConfigureAwait(false);
                    continue;
                }
            }
            if (!await next.ConfigureAwait(false)) break;
            next = null;
            var item = enumerator.Current;
            if (hideSummary && item is ProviderStreamEvent.ThoughtDelta) continue;
            bool wasRetrying = output.Retrying;
            output.Accept(item);
            if (item is ProviderStreamEvent.Completed or ProviderStreamEvent.Failed) continue;
            // Raw chunk metadata arrives with every provider payload and is folded into the
            // next segment, so it never earns its own write.
            if (item is ProviderStreamEvent.Metadata) continue;
            // Streaming payload events share the display window and the slower durable
            // window. State transitions, tool readiness and terminal settlement stay
            // immediate for both.
            bool streaming = item is ProviderStreamEvent.TextDelta or ProviderStreamEvent.ThoughtDelta
                or ProviderStreamEvent.ToolCallUpdate or ProviderStreamEvent.HostedTool
                or ProviderStreamEvent.ProtocolItem or ProviderStreamEvent.Usage;
            if (streaming && !(wasRetrying && !output.Retrying))
            {
                dirty = true;
                if (published && Environment.TickCount64 - lastPublishAt < StreamingPublishIntervalMs) continue;
                await FlushAsync().ConfigureAwait(false);
                continue;
            }
            await PublishAsync().ConfigureAwait(false);
            await PersistAsync().ConfigureAwait(false);
        }
        if (dirty) await PersistAsync().ConfigureAwait(false);
        context.CancellationToken.ThrowIfCancellationRequested();
        output.FinishRequest();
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

internal sealed class ProviderOutputAccumulator(Func<string, bool, string>? textProjection = null, string? responseEndpoint = null, string? responseModel = null,
    string? anthropicEndpoint = null, string? anthropicModel = null, string? geminiEndpoint = null, string? geminiModel = null,
    ProviderTokenUsage? priorUsage = null, long? priorThoughtTimeMs = null)
{
    private readonly StringBuilder text = new();
    private readonly StringBuilder thoughts = new();
    private readonly JsonArray segments = [];
    private readonly Dictionary<string, JsonObject> tools = new(StringComparer.Ordinal);
    private readonly JsonArray responseItems = [];
    private readonly Dictionary<string, JsonObject> hosted = new(StringComparer.Ordinal);
    private ProviderTokenUsage? completedUsage = priorUsage;
    private ProviderTokenUsage? currentUsage;
    private readonly long? seedThoughtTimeMs = priorThoughtTimeMs;
    private JsonElement? metadata;
    private int retryAttempt;
    private int retryMaximum;
    private ProviderFailure? retryFailure;
    internal bool Retrying => retryAttempt > 0;
    private long generationFirst;
    private long generationLast;
    private long generationDurationMs;
    private bool generationTiming;
    private readonly GenerationThoughtTiming thoughtTiming = SeedTiming(priorThoughtTimeMs);
    private JsonObject? currentThoughtSegment;

    private static GenerationThoughtTiming SeedTiming(long? totalDurationMs)
    {
        var timing = new GenerationThoughtTiming();
        if (totalDurationMs is { } total) timing.AdoptTotalDuration(total);
        return timing;
    }
    internal string? DeepSeekEndpoint { get; set; }
    internal JsonArray? PriorSegments { get; set; }
    internal JsonArray? Transcriptions { get; set; }
    public bool Completed { get; private set; }
    public bool HasHostedOutput => hosted.Count != 0;
    public bool HasTools => tools.Count != 0;
    public IReadOnlyList<ProviderToolCall> ReadyTools { get; private set; } = [];
    public ProviderFailure? Failure { get; private set; }
    public StoredMessageStatus Status { get; private set; } = StoredMessageStatus.Sending;

    public void Accept(ProviderStreamEvent item)
    {
        if (Retrying && item is ProviderStreamEvent.TextDelta { Text.Length: > 0 } or
            ProviderStreamEvent.ThoughtDelta { Text.Length: > 0 } or ProviderStreamEvent.ToolCallUpdate or
            ProviderStreamEvent.ToolCallsReady or ProviderStreamEvent.HostedTool or
            ProviderStreamEvent.Completed or ProviderStreamEvent.Failed)
        {
            retryAttempt = retryMaximum = 0;
            retryFailure = null;
        }
        switch (item)
        {
            case ProviderStreamEvent.Retrying value:
                retryAttempt = value.Attempt;
                retryMaximum = value.Maximum;
                retryFailure = value.Failure;
                text.Clear();
                thoughts.Clear();
                segments.Clear();
                responseItems.Clear();
                tools.Clear();
                hosted.Clear();
                ReadyTools = [];
                Failure = null;
                Completed = false;
                Status = StoredMessageStatus.Sending;
                currentUsage = null;
                metadata = null;
                ResetGenerationTiming();
                thoughtTiming.Reset();
                if (seedThoughtTimeMs is { } seedTotal) thoughtTiming.AdoptTotalDuration(seedTotal);
                currentThoughtSegment = null;
                break;
            case ProviderStreamEvent.Metadata value:
                metadata = value.Data;
                break;
            case ProviderStreamEvent.TextDelta value:
                if (value.Text.Length != 0) ObserveGenerationContent();
                // Mirrors GenerationOutputAccumulator: the first answer chunk after reasoning drops
                // its leading whitespace, and the thought span settles before the answer starts.
                string answerText = Status == StoredMessageStatus.Thinking ? value.Text.TrimStart() : value.Text;
                if (Status == StoredMessageStatus.Thinking && string.IsNullOrWhiteSpace(answerText)) break;
                if (Status == StoredMessageStatus.Thinking) FinishThoughtSpan();
                text.Append(answerText);
                Append("answer", answerText);
                if (!string.IsNullOrWhiteSpace(answerText)) Status = StoredMessageStatus.Sending;
                break;
            case ProviderStreamEvent.ThoughtDelta value:
                if (value.Text.Length != 0) ObserveGenerationContent();
                Status = StoredMessageStatus.Thinking;
                thoughtTiming.EnsureStarted();
                thoughts.Append(value.Text);
                Append("thought", value.Text);
                currentThoughtSegment = segments[^1] as JsonObject;
                break;
            case ProviderStreamEvent.ToolCallUpdate value:
                UpdateTool(value.Call);
                if (value.Call.Arguments.Length != 0) ObserveGenerationContent();
                break;
            case ProviderStreamEvent.ToolCallsReady value:
                ReadyTools = value.Calls;
                foreach (var call in value.Calls) UpdateTool(call);
                break;
            case ProviderStreamEvent.ProtocolItem value:
                responseItems.Add(JsonNode.Parse(value.Data.GetRawText()));
                break;
            case ProviderStreamEvent.HostedTool value:
                PauseGeneration();
                var id = value.Data.GetProperty("id").GetString()!;
                if (!hosted.TryGetValue(id, out var hostedSegment))
                {
                    FinishThoughtSpan();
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
                // Mirrors the Android UsageUpdate branch: reasoning tokens reported before any
                // answer mean the model is still in its thought phase.
                if (text.Length == 0 && currentUsage?.ReasoningTokenCount is > 0)
                {
                    Status = StoredMessageStatus.Thinking;
                    thoughtTiming.EnsureStarted();
                }
                break;
            case ProviderStreamEvent.Completed:
                PauseGeneration();
                FinishThoughtSpan();
                if (Status == StoredMessageStatus.Thinking) Status = StoredMessageStatus.Sending;
                Completed = true;
                break;
            case ProviderStreamEvent.Failed value:
                PauseGeneration();
                FinishThoughtSpan();
                Failure = value.Failure;
                segments.Add(ErrorSegment(value.Failure));
                break;
        }
    }

    private void ObserveGenerationContent()
    {
        long now = Stopwatch.GetTimestamp();
        if (!generationTiming)
        {
            generationTiming = true;
            generationFirst = now;
        }
        generationLast = now;
    }

    private void PauseGeneration()
    {
        if (!generationTiming) return;
        generationTiming = false;
        if (generationLast > generationFirst)
            generationDurationMs += (long)Stopwatch.GetElapsedTime(generationFirst, generationLast).TotalMilliseconds;
    }

    private void ResetGenerationTiming()
    {
        generationTiming = false;
        generationFirst = generationLast = 0;
        generationDurationMs = 0;
    }

    /// <summary>Closes the active provider request the same way GenerationManager's finally does.</summary>
    internal void FinishRequest()
    {
        PauseGeneration();
        FinishRequestUsage();
        FinishThoughtSpan();
        if (Status == StoredMessageStatus.Thinking) Status = StoredMessageStatus.Sending;
    }

    /// <summary>Completed usage of every finished provider request, including this one after FinishRequest.</summary>
    internal ProviderTokenUsage? AggregateUsage => SnapshotUsage();
    internal long? ThoughtTimeMs => thoughtTiming.TotalDurationMs;

    private ProviderTokenUsage? SnapshotUsage()
    {
        if (completedUsage is null) return currentUsage;
        if (currentUsage is null) return completedUsage;
        return completedUsage.PlusRequest(currentUsage);
    }

    // RequestTokenUsageAccumulator.finishRequest: the final snapshot of one provider request is
    // added once to the completed tool-round totals; providers that never reported usage add nothing.
    private void FinishRequestUsage()
    {
        if (currentUsage is not { } usage) return;
        var requestUsage = usage with
        {
            GenerationDurationMs = usage.GenerationDurationMs ??
                (generationDurationMs > 0 ? generationDurationMs : null)
        };
        completedUsage = completedUsage is null ? requestUsage : completedUsage.PlusRequest(requestUsage);
        currentUsage = null;
    }

    private void FinishThoughtSpan()
    {
        thoughtTiming.FinishCurrent();
        if (currentThoughtSegment is not null)
        {
            if (thoughtTiming.CurrentDurationMs > 0) currentThoughtSegment["durationMs"] = thoughtTiming.CurrentDurationMs;
            else currentThoughtSegment.Remove("durationMs");
            currentThoughtSegment.Remove("durationSampledAtElapsedRealtimeMs");
            currentThoughtSegment = null;
        }
        thoughtTiming.ResetCurrentDuration();
    }

    private void SampleLiveThought()
    {
        if (currentThoughtSegment is null) return;
        if (thoughtTiming.LiveDurationMs() is { } duration) currentThoughtSegment["durationMs"] = duration;
        if (thoughtTiming.IsRunning) currentThoughtSegment["durationSampledAtElapsedRealtimeMs"] = Environment.TickCount64;
        else currentThoughtSegment.Remove("durationSampledAtElapsedRealtimeMs");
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
            FinishThoughtSpan();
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

    // TargetResolved parity: the resolved device is written as soon as execution picks it,
    // so the label no longer waits for the result envelope or a model-supplied server argument.
    public void ToolTarget(string streamKey, string target)
    {
        if (tools.TryGetValue(streamKey, out var segment)) segment["toolTarget"] = target;
    }

    public void ToolProgress(string streamKey, string? text, int? percent)
    {
        if (!tools.TryGetValue(streamKey, out var segment)) return;
        if (text is not null)
        {
            segment["toolState"] = "running";
            segment["content"] = text;
        }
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
        currentUsage = ProviderTokenUsage.FromOpenAiUsage(usage);
    }

    public JsonObjectPayload PassSnapshot() => Snapshot(includePrior: false);

    internal JsonObjectPayload InstructionFailure(string message)
    {
        const string code = "instruction_storage";
        var result = JsonNode.Parse(Snapshot().Json)!.AsObject();
        result["errorCode"] = code;
        result["statusDetail"] = message;
        result["segments"]!.AsArray().Add(new JsonObject { ["type"] = "error", ["content"] = message, ["errorCode"] = code });
        return new JsonObjectPayload(result.ToJsonString());
    }

    private static JsonObject ErrorSegment(ProviderFailure failure) => new()
    {
        ["type"] = "error", ["content"] = failure.Message,
        ["errorCode"] = "provider_" + failure.Kind.ToString().ToLowerInvariant()
    };

    public JsonObjectPayload Snapshot(bool includePrior = true, bool success = false)
    {
        SampleLiveThought();
        var result = new JsonObject { ["text"] = textProjection?.Invoke(text.ToString(), success) ?? text.ToString(), ["thoughts"] = thoughts.ToString(),
            ["retryAttempt"] = retryAttempt, ["retryMaximum"] = retryMaximum, ["segments"] = segments.DeepClone() };
        if (Transcriptions is { Count: > 0 })
        {
            var all = result["segments"]!.AsArray();
            for (int i = Transcriptions.Count - 1; i >= 0; i--) all.Insert(0, Transcriptions[i]?.DeepClone());
        }
        if (textProjection is not null)
        {
            var transformed = new JsonArray();
            foreach (var segment in segments.OfType<JsonObject>())
                if (segment["type"]?.GetValue<string>() is not ("answer" or "tool")) transformed.Add(segment.DeepClone());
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
        // Only the in-memory protocol snapshot can carry a refused Compact tool round.
        bool retainProtocol = textProjection is null || !includePrior;
        if (retainProtocol && responseEndpoint is not null)
        {
            result["responseItems"] = responseItems.DeepClone();
            result["responseEndpoint"] = responseEndpoint;
            result["responseModel"] = responseModel;
        }
        if (retainProtocol && anthropicEndpoint is not null)
        {
            result["anthropicBlocks"] = responseItems.DeepClone();
            result["anthropicEndpoint"] = anthropicEndpoint;
            result["anthropicModel"] = anthropicModel;
        }
        if (retainProtocol && geminiEndpoint is not null)
        {
            result["geminiParts"] = responseItems.DeepClone();
            result["geminiEndpoint"] = geminiEndpoint;
            result["geminiModel"] = geminiModel;
        }
        if (SnapshotUsage() is { } usage) usage.ApplyTo(result);
        if (thoughtTiming.TotalDurationMs is { } thoughtTotal) result["thoughtTimeMs"] = thoughtTotal;
        // Keep a retry diagnostic out of the speculative segments and the next request.
        if (retryFailure is not null) result["segments"]!.AsArray().Add(ErrorSegment(retryFailure));
        if ((Failure ?? retryFailure) is { } problem)
        {
            result["errorCode"] = "provider_" + problem.Kind.ToString().ToLowerInvariant();
            result["statusDetail"] = problem.Message;
        }
        return new JsonObjectPayload(result.ToJsonString());
    }
}
