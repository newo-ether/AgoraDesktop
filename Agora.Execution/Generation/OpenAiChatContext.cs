using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public static partial class OpenAiChatContext
{
    public static async Task<OpenAiChatRequest> CompileAsync(DurableGraphSnapshot graph, string parentMessageId,
        OpenAiChatConfiguration configuration, CancellationToken cancellationToken = default, JsonElement? toolDefinitions = null)
    {
        var payload = await CompileBodyAsync(graph, parentMessageId, configuration, cancellationToken, toolDefinitions).ConfigureAwait(false);
        return await FinalizeRequestAsync(configuration, payload, graph.Conversation.Id, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<JsonObject> CompileBodyAsync(DurableGraphSnapshot graph, string parentMessageId,
        OpenAiChatConfiguration configuration, CancellationToken cancellationToken = default, JsonElement? toolDefinitions = null,
        JsonArray? refusedMessages = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(configuration);
        var messages = await CompileMessagesAsync(graph, parentMessageId, configuration, cancellationToken).ConfigureAwait(false);
        TrimRequestMessages(messages, configuration, toolDefinitions);
        if (refusedMessages is not null)
            foreach (var message in refusedMessages) messages.Add(message!.DeepClone());
        var body = JsonNode.Parse(configuration.Options.Json)!.AsObject();
        if (configuration.ToolsDisabled)
        {
            // Tool declarations for Compact may only come from the local registry below.
            body.Remove("tools");
            body.Remove("tool_choice");
            body.Remove("parallel_tool_calls");
            body.Remove("functions");
            body.Remove("function_call");
        }
        body["model"] = configuration.ApiModel;
        body["stream"] = true;
        body["messages"] = messages;
        // Mirrors BaseOpenAiProvider: the OpenAI Chat stream only reports usage when asked.
        if (configuration.Protocol == ProviderProtocol.OpenAiChat)
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        var chat = JsonSerializer.SerializeToElement(body);
        // Transcription and tool results can change the compiled input after admission.
        configuration.CheckCompactCapacity(chat, toolDefinitions, refusedMessages?.Count ?? 0);
        return JsonNode.Parse(configuration.CompilePayload(chat).GetRawText())!.AsObject();
    }

    internal static async Task<OpenAiChatRequest> FinalizeRequestAsync(OpenAiChatConfiguration configuration,
        JsonObject compiledPayload, string? sessionId, CancellationToken cancellationToken)
    {
        ApplyConversationCache(configuration, compiledPayload, sessionId);
        if (configuration.AccountTransport is not { } transport)
        {
            return new OpenAiChatRequest(configuration.Endpoint, JsonSerializer.SerializeToElement(compiledPayload),
                configuration.BearerToken, configuration.Headers, protocol: configuration.Protocol);
        }

        var headers = new Dictionary<string, string>(configuration.Headers, StringComparer.OrdinalIgnoreCase);
        if (transport.IsOpenCodeAccount)
        {
            if (configuration.Endpoint.AbsoluteUri != OpenCodeAccount.GoBaseUrl + "/chat/completions")
                throw new InvalidOperationException("OpenCode Account requires the Go chat endpoint.");
            headers["x-opencode-session"] = ChatGptResponsesAdapter.IsValidSessionHeader(sessionId)
                ? sessionId! : Guid.NewGuid().ToString("N");
        }
        foreach (var (key, value) in await transport.ResolveHeadersAsync(cancellationToken).ConfigureAwait(false))
            headers[key] = value;

        if (transport.IsChatGptAccount)
        {
            if (ChatGptResponsesAdapter.IsValidSessionHeader(sessionId))
                headers["session-id"] = sessionId!;
            ChatGptResponsesAdapter.Transform(compiledPayload);
        }

        return new OpenAiChatRequest(configuration.Endpoint, JsonSerializer.SerializeToElement(compiledPayload),
            bearerToken: null, headers: headers, protocol: configuration.Protocol)
        {
            RetryRateLimit = transport.RetryRateLimit
        };
    }

    private static void ApplyConversationCache(OpenAiChatConfiguration configuration, JsonObject body, string? sessionId)
    {
        if (configuration.Protocol is not (ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses)) return;
        var account = configuration.AccountTransport?.IsChatGptAccount == true;
        if (!account && configuration.PromptCache == OpenAiPromptCache.None) return;
        if (!string.IsNullOrWhiteSpace(sessionId) && !body.ContainsKey("prompt_cache_key"))
            body["prompt_cache_key"] = sessionId;

        // Account instructions and namespaces belong to ChatGptResponsesAdapter.Transform.
        if (account) return;
        var model = configuration.ApiModel;
        if (configuration.PromptCache == OpenAiPromptCache.Custom)
        {
            if (body["prompt_cache_key"] is not JsonValue key || !key.TryGetValue<string>(out var text) ||
                string.IsNullOrWhiteSpace(text)) return;
            model = model[(model.LastIndexOf('/') + 1)..];
        }
        if (!ChatGptResponsesAdapter.UsesInstructionSuffix(model)) return;
        var messages = body[configuration.ResponsesApi ? "input" : "messages"]!.AsArray();
        foreach (var message in messages.OfType<JsonObject>())
            if (message["role"]?.GetValue<string>() == "system" && message["type"]?.GetValue<string>() is null or "message")
                message["role"] = "developer";
    }

    internal static async Task<JsonArray> CompileMessagesAsync(DurableGraphSnapshot graph, string parentMessageId,
        OpenAiChatConfiguration configuration, CancellationToken cancellationToken, bool accountPendingTools = false, Dictionary<JsonNode, HashSet<string>>? sources = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentMessageId);
        var rows = graph.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var path = new List<StoredMessage>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? next = parentMessageId;
        while (next is not null)
        {
            if (!visited.Add(next) || !rows.TryGetValue(next, out var row) || row.ConversationId != graph.Conversation.Id)
                throw new InvalidDataException("Provider context has a missing, foreign or cyclic parent.");
            path.Add(row);
            if (IsCompact(row) && row.Status == StoredMessageStatus.Success) break;
            next = row.ParentId;
        }
        path.Reverse();
        var protocolChildren = graph.Messages
            .Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal) || m.Id.StartsWith("result_", StringComparison.Ordinal))
            .ToLookup(m => m.ParentId);
        var resultsByParent = graph.Messages.Where(m => m.Id.StartsWith("result_", StringComparison.Ordinal) ||
            (m.Role == StoredMessageRole.User && !IsSyncedHistory(m) && ToolSegments(m.Payload.Element).Any()))
            .ToLookup(m => m.ParentId);
        SavedImageDescriptions? descriptions = configuration.PassTranscription;
        if (descriptions is null && accountPendingTools && configuration.Transcription != null)
            descriptions = new SavedImageDescriptions();
        if (descriptions is not null)
        {
            var restoreRows = new List<StoredMessage>(path);
            var seenRestore = path.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            void CollectProtocol(string parentId, string runId)
            {
                foreach (var child in protocolChildren[parentId].Where(c => c.RunId == runId)
                    .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal))
                {
                    if (!seenRestore.Add(child.Id)) continue;
                    restoreRows.Add(child);
                    CollectProtocol(child.Id, runId);
                }
            }
            foreach (var row in path)
                if (!row.Id.StartsWith("tool_", StringComparison.Ordinal) && !row.Id.StartsWith("result_", StringComparison.Ordinal))
                    CollectProtocol(row.Id, row.RunId);
            descriptions.Restore(restoreRows);
        }
        var messages = new JsonArray();
        var projection = await configuration.ResolvePromptAsync(cancellationToken).ConfigureAwait(false);
        var prompt = projection.System;
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(prompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = prompt });
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var usedCallIds = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? peerReservedIds = null;
        HashSet<string> NativeCallIds()
        {
            var runs = path.Select(m => m.RunId).ToHashSet(StringComparer.Ordinal);
            return graph.Messages.Where(m => m.Role == StoredMessageRole.Model && runs.Contains(m.RunId) &&
                    !IsSyncedHistory(m))
                .SelectMany(m => ToolSegments(m.Payload.Element))
                .Select(t => Text(t, "toolCallId")).ToHashSet(StringComparer.Ordinal);
        }
        var notices = new List<(string Id, string Notice)>();
        void FlushNotices()
        {
            if (notices.Count == 0) return;
            var notice = new JsonObject { ["role"] = "user", ["content"] = string.Join("\n\n", notices.Select(x => x.Notice)) };
            messages.Add(notice);
            foreach (var (id, _) in notices) Track(notice, id);
            notices.Clear();
        }
        bool hasUserAfterCompact = false;
        void Track(JsonNode node, string id)
        {
            if (sources is null) return;
            if (!sources.TryGetValue(node, out var ids)) sources[node] = ids = new(StringComparer.Ordinal);
            ids.Add(id);
        }
        void Ordinary(string role, string text, string id)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            AddOrdinary(messages, role, text); Track(messages[^1]!, id);
        }
        void Append(JsonObject message, string id) { messages.Add(message); Track(message, id); }
        async Task EmitRowAsync(StoredMessage row, bool stripCommittedTools, bool afterCompact)
        {
            if (!emitted.Add(row.Id)) return;
            if (IsCompact(row))
            {
                if (row.Status == StoredMessageStatus.Success)
                    Ordinary("user", "<context_summary>\n" + Text(row.Payload.Element, "text") + "\n</context_summary>" +
                        configuration.Plan?.Render(row.Payload.Element), row.Id);
                return;
            }
            var payload = row.Payload.Element;
            var allTools = ToolSegments(payload).ToArray();
            var tools = stripCommittedTools
                ? allTools.Where(t => !t.TryGetProperty("toolRoundId", out _)).ToArray()
                : allTools;
            bool isTool = row.Id.StartsWith("tool_", StringComparison.Ordinal);
            bool isResult = row.Id.StartsWith("result_", StringComparison.Ordinal);
            bool terminal = !isTool && !isResult && (row.Role == StoredMessageRole.Error ||
                row.Status is StoredMessageStatus.Error or StoredMessageStatus.Stopped);
            if (terminal)
            {
                var (visible, notice) = TerminalProjection(row, configuration.ErrorLanguage);
                if (!string.IsNullOrWhiteSpace(visible))
                    Ordinary("assistant", projection.Project(row, visible), row.Id);
                notices.Add((row.Id, notice));
            }
            else if (!isResult && row.Role == StoredMessageRole.User) FlushNotices();

            if (tools.Length != 0 || isTool || isResult ||
                IsSyncedHistory(row) && !stripCommittedTools && HasHostedTool(payload))
            {
                bool synced = IsSyncedHistory(row);
                var children = isResult ? [] : resultsByParent[row.Id]
                    .Where(m => m.RunId == row.RunId && m.ConversationId == row.ConversationId &&
                        synced == IsSyncedHistory(m) && !emitted.Contains(m.Id))
                    .OrderBy(m => m.RunSequence).ThenBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal)
                    .ToArray();
                bool compatible = CompatibleSignedRound(row, configuration);
                var results = compatible && !terminal && !isResult
                    ? MatchRound(row, tools, children, synced ? peerReservedIds ??= NativeCallIds() : usedCallIds) : null;
                if (results is null)
                {
                    // A damaged or interrupted round is context, never a replayable call.
                    // In particular, never pair results by position when explicit ids disagree.
                    string reason = isResult ? "the stored tool result had no matching tool call" :
                        !compatible ? "its opaque protocol metadata is not compatible with " + configuration.Protocol :
                        "the stored tool round was incomplete or damaged";
                    if (!terminal && !isResult && row.Role == StoredMessageRole.Model)
                        Ordinary("assistant", Text(payload, "text"), row.Id);
                    Ordinary("user", ArchivedActivity(row, children, stripCommittedTools, reason), row.Id);
                    foreach (var child in children)
                    {
                        emitted.Add(child.Id);
                        Track(messages[^1]!, child.Id);
                    }
                    if (afterCompact && (row.Role == StoredMessageRole.User || children.Length != 0)) hasUserAfterCompact = true;
                    if (!compatible && !synced && !terminal && row.Role == StoredMessageRole.Model)
                        await AppendToolImages().ConfigureAwait(false);
                    return;
                }
                var calls = new JsonArray();
                foreach (var tool in tools)
                    calls.Add(new JsonObject { ["id"] = Text(tool, "toolCallId"), ["type"] = "function", ["function"] = new JsonObject
                    { ["name"] = Text(tool, "toolName"), ["arguments"] = Text(tool, "toolArgs") } });
                async Task AppendToolImages()
                {
                    var paths = tools.Where(t => t.TryGetProperty("toolImages", out var entries) && entries.ValueKind == JsonValueKind.Array)
                        .SelectMany(t => t.GetProperty("toolImages").EnumerateArray())
                        .Where(t => !t.TryGetProperty("previewOnly", out var local) || local.ValueKind != JsonValueKind.True)
                        .Select(t => Text(t, "path")).Where(p => p.Length > 0).ToArray();
                    if (paths.Length == 0) return;
                    var media = await ImageContentAsync("[Tool result images]", JsonSerializer.SerializeToElement(paths),
                        configuration.MediaRoot, cancellationToken, accountPendingTools, row.Id, descriptions).ConfigureAwait(false);
                    Append(new JsonObject { ["role"] = "user", ["content"] = media }, row.Id);
                    if (afterCompact) hasUserAfterCompact = true;
                }
                var assistant = new JsonObject { ["role"] = "assistant", ["content"] = Text(payload, "text"), ["tool_calls"] = calls };
                AttachProtocolHistory(assistant, row, configuration);
                Append(assistant, row.Id);
                foreach (var result in results)
                {
                    emitted.Add(result.Id);
                    if (afterCompact) hasUserAfterCompact = true;
                    var tool = ToolSegments(result.Payload.Element).Single();
                    Append(new JsonObject { ["role"] = "tool", ["tool_call_id"] = Text(tool, "toolCallId"),
                        ["content"] = string.IsNullOrWhiteSpace(Text(tool, "toolResult"))
                            ? "[Tool returned no textual output]" : Text(tool, "toolResult") }, result.Id);
                }
                await AppendToolImages().ConfigureAwait(false);
                return;
            }
            if (terminal) return;
            var rawText = Text(payload, "text");
            var text = string.IsNullOrWhiteSpace(rawText) ? "" : projection.Project(row, rawText);
            if (row.Role == StoredMessageRole.User)
            {
                if (afterCompact) hasUserAfterCompact = true;
                text = AppendFileText(text, payload, configuration);
                if (path.Count != 0 && IsCompact(path[0]) && !row.Id.StartsWith("result_", StringComparison.Ordinal))
                    text += configuration.Plan?.Render(payload);
            }
            JsonNode content = JsonValue.Create(text)!;
            if (row.Role == StoredMessageRole.User && payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() != 0)
                content = await ImageContentAsync(text, images, configuration.MediaRoot, cancellationToken, accountPendingTools,
                    row.Id, descriptions).ConfigureAwait(false);
            var ordinary = new JsonObject { ["role"] = row.Role == StoredMessageRole.User ? "user" : "assistant", ["content"] = content };
            AttachProtocolHistory(ordinary, row, configuration);
            projection.ProjectGeminiHistory(ordinary, row, Text(payload, "text"));
            if (string.IsNullOrWhiteSpace(text) && content is not JsonArray && !HasRichProtocolItems(ordinary))
                return;
            if (content is JsonArray || HasProtocolHistory(ordinary)) Append(ordinary, row.Id);
            else Ordinary(row.Role == StoredMessageRole.User ? "user" : "assistant", text, row.Id);
        }
        async Task EmitProtocolSubtreeAsync(StoredMessage node, string runId, bool afterCompact)
        {
            if (node.RunId != runId) return;
            await EmitRowAsync(node, stripCommittedTools: false, afterCompact).ConfigureAwait(false);
            foreach (var child in protocolChildren[node.Id].Where(c => c.RunId == runId)
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal))
                await EmitProtocolSubtreeAsync(child, runId, afterCompact).ConfigureAwait(false);
        }
        for (int i = 0; i < path.Count; i++)
        {
            var row = path[i];
            bool afterCompact = i > 0;
            bool isProtocol = row.Id.StartsWith("tool_", StringComparison.Ordinal) || row.Id.StartsWith("result_", StringComparison.Ordinal);
            if (isProtocol)
            {
                await EmitRowAsync(row, stripCommittedTools: false, afterCompact).ConfigureAwait(false);
                continue;
            }
            if (i + 1 < path.Count && path[i + 1].RunId == row.RunId &&
                (path[i + 1].Id.StartsWith("tool_", StringComparison.Ordinal) || path[i + 1].Id.StartsWith("result_", StringComparison.Ordinal)))
            {
                // Only the model checkpoint is redundant. Imported inline trees
                // may attach the first protocol request directly to the question.
                if (row.Role == StoredMessageRole.User)
                    await EmitRowAsync(row, stripCommittedTools: false, afterCompact).ConfigureAwait(false);
                continue;
            }
            var toolRoots = protocolChildren[row.Id]
                .Where(c => c.RunId == row.RunId && c.Id.StartsWith("tool_", StringComparison.Ordinal))
                .OrderBy(c => c.RunSequence).ThenBy(c => c.Timestamp).ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
            foreach (var root in toolRoots)
                await EmitProtocolSubtreeAsync(root, row.RunId, afterCompact).ConfigureAwait(false);
            if (toolRoots.Length > 0 && IsInFlight(row.Status))
            {
                if (accountPendingTools)
                    await EmitRowAsync(row, stripCommittedTools: true, afterCompact).ConfigureAwait(false);
                continue;
            }
            await EmitRowAsync(row, stripCommittedTools: toolRoots.Length > 0, afterCompact).ConfigureAwait(false);
        }
        FlushNotices();
        if (configuration.InitialUserPrompt is not null)
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = configuration.InitialUserPrompt });
        else if (path.Count > 0 && IsCompact(path[0]) && !hasUserAfterCompact)
            AddOrdinary(messages, "user", "Please continue.");
        if (configuration.ReplayReasoning && configuration.Protocol == ProviderProtocol.OpenAiChat)
            foreach (var message in messages.OfType<JsonObject>())
                if (message["role"]?.GetValue<string>() == "assistant") message["reasoning_content"] ??= "";
        return messages;
    }

    private static void AttachProtocolHistory(JsonObject message, StoredMessage row, OpenAiChatConfiguration configuration)
    {
        if (row.Role != StoredMessageRole.Model || row.Status != StoredMessageStatus.Success) return;
        AttachProtocolHistory(message, row.Payload.Element, configuration);
    }
    internal static void AttachProtocolHistory(JsonObject message, JsonElement payload, OpenAiChatConfiguration configuration)
    {
        var (itemsName, endpointName, modelName, target) = configuration.Protocol switch
        {
            ProviderProtocol.OpenAiResponses => ("responseItems", "responseEndpoint", "responseModel", "agora_response_items"),
            ProviderProtocol.Anthropic => ("anthropicBlocks", "anthropicEndpoint", "anthropicModel", "agora_anthropic_blocks"),
            ProviderProtocol.Gemini => ("geminiParts", "geminiEndpoint", "geminiModel", "agora_gemini_parts"),
            _ => ("", "", "", "")
        };
        if (configuration.ReplayReasoning && configuration.Protocol == ProviderProtocol.OpenAiChat)
            message["reasoning_content"] = Text(payload, "thoughts");
        if (configuration.SupportsDeepSeekSearch && Text(payload, "deepSeekEndpoint") == configuration.Endpoint.AbsoluteUri &&
            Text(payload, "deepSeekModel") == configuration.ApiModel)
        {
            if (payload.TryGetProperty("deepSeekCalls", out var steps) && steps.ValueKind == JsonValueKind.Array)
                message["server_tool_calls"] = JsonNode.Parse(steps.GetRawText());
            if (configuration.Options.Element.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.Object &&
                Text(thinking, "type") == "enabled") message["reasoning_content"] = Text(payload, "deepSeekThought");
        }
        if (target.Length != 0 && Text(payload, endpointName) == configuration.Endpoint.AbsoluteUri && Text(payload, modelName) == configuration.ApiModel &&
            payload.TryGetProperty(itemsName, out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() != 0)
            message[target] = JsonNode.Parse(items.GetRawText());
    }

    private static bool CompatibleSignedRound(StoredMessage row, OpenAiChatConfiguration configuration)
    {
        if (configuration.Protocol == ProviderProtocol.Gemini && configuration.ApiModel.Contains("gemini-3", StringComparison.OrdinalIgnoreCase))
        {
            var replay = new JsonObject();
            AttachProtocolHistory(replay, row, configuration);
            return replay["agora_gemini_parts"] is JsonArray parts &&
                parts.OfType<JsonObject>().Any(part => part["functionCall"] is not null) &&
                parts.OfType<JsonObject>().Where(part => part["functionCall"] is not null)
                    .All(part => !string.IsNullOrWhiteSpace(part["thoughtSignature"]?.GetValue<string>()));
        }
        if (configuration.Protocol != ProviderProtocol.Anthropic ||
            !configuration.Options.Element.TryGetProperty("thinking", out var thinking) ||
            Text(thinking, "type") is not ("enabled" or "adaptive")) return true;
        var payload = row.Payload.Element;
        return Text(payload, "anthropicEndpoint") == configuration.Endpoint.AbsoluteUri && Text(payload, "anthropicModel") == configuration.ApiModel &&
            payload.TryGetProperty("anthropicBlocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array && blocks.GetArrayLength() != 0;
    }

    private static bool IsInFlight(StoredMessageStatus status) => status is StoredMessageStatus.Sending or
        StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
    private static bool IsCompact(StoredMessage message) => message.Id.StartsWith("compact_", StringComparison.Ordinal);
    private static string Text(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
    internal static IEnumerable<JsonElement> ToolSegments(JsonElement payload) =>
        payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
            ? segments.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object && Text(s, "type") == "tool").ToArray() : [];
    private static bool HasRichProtocolItems(JsonObject value) => value.ContainsKey("agora_response_items") ||
        value.ContainsKey("agora_anthropic_blocks") || value.ContainsKey("agora_gemini_parts") ||
        value.ContainsKey("server_tool_calls");
    private static bool HasProtocolHistory(JsonObject value) => HasRichProtocolItems(value) ||
        value.ContainsKey("reasoning_content");
    private static void AddOrdinary(JsonArray messages, string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (role != "user" && messages.LastOrDefault() is JsonObject last && last["role"]?.GetValue<string>() == role && last["tool_calls"] is null && last["content"] is JsonValue && !HasProtocolHistory(last))
            last["content"] = last["content"]!.GetValue<string>() + "\n\n" + text;
        else if (role != "user" && messages.LastOrDefault() is JsonObject media && media["role"]?.GetValue<string>() == role && media["content"] is JsonArray parts && !HasProtocolHistory(media))
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        else messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
    }
}
