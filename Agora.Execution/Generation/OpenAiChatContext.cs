using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;
using static Agora.Execution.ProviderHistory;

namespace Agora.Execution;

public static class OpenAiChatContext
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

        if (configuration.Endpoint.AbsoluteUri != transport.Endpoint.AbsoluteUri)
            throw new InvalidOperationException("Account requests require the original provider endpoint.");
        var headers = new Dictionary<string, string>(configuration.Headers, StringComparer.OrdinalIgnoreCase);
        if (transport.IsOpenCodeAccount)
        {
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

    public static bool IsFileReference(JsonElement item) => ProviderAttachments.IsFileReference(item);

    internal static async Task<IReadOnlySet<string>> RetainedMessageIdsAsync(DurableGraphSnapshot graph, string tail,
        OpenAiChatConfiguration configuration, JsonElement tools, CancellationToken token)
    {
        var sources = new Dictionary<JsonNode, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var messages = await CompileMessagesAsync(graph, tail, configuration, token, accountPendingTools: true, sources: sources).ConfigureAwait(false);
        var original = messages.ToArray();
        int start = TrimRequestMessages(messages, configuration, tools);
        return original.Skip(start).OfType<JsonNode>().Where(sources.ContainsKey)
            .SelectMany(node => sources[node]).ToHashSet(StringComparer.Ordinal);
    }

    // Drop only an old prefix, never half a tool round. The newest legal user-anchored unit always survives.
    private static int TrimRequestMessages(JsonArray messages, OpenAiChatConfiguration configuration, JsonElement? tools)
    {
        if (configuration.RequestTokenBudget is not { } budget || configuration.OutputTextProjection is not null) return 0;
        int initial = configuration.InitialUserPrompt is null ? 0 : 1;
        // Compose's limitContext rounds each atomic unit once. The full context ring
        // instead rounds the sum once. Keep those two independent rounding boundaries.
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }), tools,
            configuration.ApiModel, initial != 0);
        long remaining = Math.Max(1L, (long)budget - estimate.System - estimate.Tools);
        int selected = -1;
        int index = messages.Count - initial - 1;
        while (index >= 0)
        {
            int last = index;
            // A synthetic user image projection follows the result rows but does
            // not make the preceding tool round a legal place to start history.
            if (index > 0 && Role(index) == "user" && Role(index - 1) == "tool" &&
                messages[index]?["content"] is JsonArray { Count: > 0 } parts &&
                parts[0]?["text"]?.GetValue<string>() == "[Tool result images]") index--;
            while (index > 0 && Role(index) == "tool") index--;
            if (Role(index) is "system" or "developer") break;
            long raw = 0;
            for (int i = index; i <= last; i++) raw += estimate.Rows[i];
            remaining -= ContextTokenEstimate.Margin(raw);
            if (selected >= 0 && remaining < 0) break;
            if (Role(index) == "user") selected = index;
            if (selected >= 0 && remaining <= 0) break;
            index--;
        }
        // No ordinary user at all means no replayable history. Keep only fixed
        // system instructions and an optional initial user prompt.
        if (selected < 0) selected = messages.Count - initial;
        if (selected == 0 || Role(selected - 1) is "system" or "developer") return 0;
        string? Role(int i) => messages[i]?["role"]?.GetValue<string>();
        var fixedRows = messages.Where(node => node?["role"]?.GetValue<string>() is "system" or "developer").ToArray();
        // Reparent the retained rows without cloning embedded image data.
        var kept = messages.Skip(selected).ToArray();
        messages.Clear();
        foreach (var row in fixedRows) messages.Add(row);
        foreach (var row in kept) messages.Add(row);
        return selected;
    }

    internal static async Task<JsonArray> CompileMessagesAsync(DurableGraphSnapshot graph, string parentMessageId,
        OpenAiChatConfiguration configuration, CancellationToken cancellationToken, bool accountPendingTools = false, Dictionary<JsonNode, HashSet<string>>? sources = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentMessageId);
        var branch = new ProviderContextGraph(graph, parentMessageId);
        var path = branch.Path;
        var resultsByParent = branch.ResultsByParent;
        var descriptions = branch.RestoreDescriptions(configuration, accountPendingTools);
        var messages = new JsonArray();
        var projection = await configuration.ResolvePromptAsync(cancellationToken).ConfigureAwait(false);
        var prompt = projection.System;
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(prompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = prompt });
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var usedCallIds = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? peerReservedIds = null;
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
                    ? MatchRound(row, tools, children, synced ? peerReservedIds ??= branch.NativeCallIds() : usedCallIds) : null;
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
                    var media = await ProviderAttachments.ImageContentAsync("[Tool result images]", JsonSerializer.SerializeToElement(paths),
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
                text = ProviderAttachments.AppendFileText(text, payload, configuration);
                if (path.Count != 0 && IsCompact(path[0]) && !row.Id.StartsWith("result_", StringComparison.Ordinal))
                    text += configuration.Plan?.Render(payload);
            }
            JsonNode content = JsonValue.Create(text)!;
            if (row.Role == StoredMessageRole.User && payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() != 0)
                content = await ProviderAttachments.ImageContentAsync(text, images, configuration.MediaRoot, cancellationToken, accountPendingTools,
                    row.Id, descriptions).ConfigureAwait(false);
            var ordinary = new JsonObject { ["role"] = row.Role == StoredMessageRole.User ? "user" : "assistant", ["content"] = content };
            AttachProtocolHistory(ordinary, row, configuration);
            projection.ProjectGeminiHistory(ordinary, row, Text(payload, "text"));
            if (string.IsNullOrWhiteSpace(text) && content is not JsonArray && !HasRichProtocolItems(ordinary))
                return;
            if (content is JsonArray || HasProtocolHistory(ordinary)) Append(ordinary, row.Id);
            else Ordinary(row.Role == StoredMessageRole.User ? "user" : "assistant", text, row.Id);
        }
        await branch.VisitAsync(accountPendingTools, EmitRowAsync).ConfigureAwait(false);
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

    internal static IEnumerable<JsonElement> ToolSegments(JsonElement payload) => ProviderHistory.ToolSegments(payload);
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
