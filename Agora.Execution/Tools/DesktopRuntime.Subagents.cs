using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed record SubagentSummary(string Id, string Title, string? ModelId, string ParentConversationId,
    string Status, string? ErrorText = null, string? ErrorCode = null);

public sealed partial class DesktopRuntime
{
    private sealed record AgentResult(string Id, string Status, string Text, string? ErrorText = null, string? ErrorCode = null);
    public event Action<string>? AgentActivityChanged
    {
        add => Host.AgentSlots!.Changed += value;
        remove => Host.AgentSlots!.Changed -= value;
    }

    public IReadOnlySet<string> ReadGeneratingConversations()
    {
        var running = Host.ReadActiveConversations();
        var slots = Host.AgentSlots!.Snapshot();
        return slots.Length == 0 ? running : running.Concat(slots).ToHashSet(StringComparer.Ordinal);
    }

    public Task DeleteConversationTreeAsync(StoredConversation expected) =>
        DeleteTreeAsync(expected, null);

    internal async Task DeleteTreeAsync(StoredConversation expected, BranchDeletion? branch)
    {
        var parent = Host.OpenConversation(expected.Id);
        await parent.ReserveGraphMaintenanceAsync().ConfigureAwait(false);
        var reserved = new List<ConversationRuntime>();
        bool deleted = false;
        try
        {
            if (Store.ReadChatHeader(expected.Id) != expected || SqliteConversationStore.AgentParent(expected) != null)
                throw new InvalidOperationException("The conversation changed. Refresh before deleting.");
            if (branch != null && branch.Target.ConversationId != expected.Id)
                throw new InvalidOperationException("Deletion target belongs to another conversation.");
            branch?.CheckScope(Store);
            var children = Store.ReadAgents(expected.Id);
            var pending = new List<Task>();
            foreach (var child in children)
            {
                var session = Host.OpenConversation(child.Id);
                var completion = await session.ReserveChildDeletionAsync(expected.Id).ConfigureAwait(false);
                reserved.Add(session);
                if (completion != null) pending.Add(completion);
            }
            foreach (var id in children.Select(c => c.Id).Append(expected.Id))
                if (Automation.Loops.Any(l => l.ConversationId == id && l.Active)) StopLoop(id);
            await Task.WhenAll(pending).ConfigureAwait(false);
            deleted = await Task.Run(() => branch == null
                ? Store.DeleteConversation(expected, localOnly: true)
                : branch.Commit(Store)).ConfigureAwait(false);
            if (!deleted) throw new InvalidOperationException("Conversation already deleted.");
        }
        finally
        {
            try { await Task.WhenAll(reserved.Select(c => c.EndChildDeletionAsync(deleted))).ConfigureAwait(false); }
            finally
            {
                if (deleted) await FinishDeletionAsync([.. reserved, parent]).ConfigureAwait(false);
                else await parent.ReleaseGraphMaintenanceAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task FinishDeletionAsync(ConversationRuntime[] sessions)
    {
        try
        {
            foreach (var session in sessions)
            {
                string id = session.ConversationId;
                draftGenerationParameters.TryRemove(id, out _);
                draftControls.TryRemove(id, out _);
                draftSystemPrompts.TryRemove(id, out _);
            }
            await Task.Run(() =>
            {
                foreach (var session in sessions)
                    Automation.RemoveTaskHistoryForConversation(session.ConversationId);
            }).ConfigureAwait(false);
        }
        finally { await Host.RetireDeletedAsync(sessions).ConfigureAwait(false); }
    }

    public void SetAgentLimits(int total, int concurrent)
    {
        total = Math.Clamp(total, 1, 16);
        Settings.Update(root =>
        {
            root["subagentMaxTotal"] = total;
            root["subagentMaxConcurrent"] = Math.Clamp(concurrent, 1, total);
        });
        Host.AgentSlots!.Pulse();
    }

    public bool SubagentsEnabled => ReadSwitch("subagentToolsEnabled", false);
    public bool SubagentDeletionEnabled => ReadSwitch("subagentDeleteEnabled", false);
    public int SubagentTotal => SettingInt(Settings.Read().Element, "subagentMaxTotal", 16, 1, 16);
    public int SubagentConcurrent => Math.Min(SubagentTotal, SettingInt(Settings.Read().Element, "subagentMaxConcurrent", 4, 1, 16));
    public bool GroupSubagents => Text(ProviderRoot(), "subagentCapsuleDisplayMode") != "individual";
    public string? RecommendedAgentModel => Text(ProviderRoot(), "subagentRecommendedModel");

    public string[] AgentModels()
    {
        var selected = (ProviderRoot()["subagentEnabledModels"] as JsonArray)?.OfType<JsonValue>()
            .Select(node => node.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (selected is not { Count: > 0 }) return [];
        return ReadChatModels(null).Choices.Select(m => m.Reference.Prefixed).Where(selected.Contains).Distinct().ToArray();
    }

    private static AgentResult? CompletionOf(StoredConversation chat)
    {
        if (Field(chat, "subagentResultJson") is not { } raw) return null;
        try { return JsonSerializer.Deserialize<AgentResult>(raw, ToolJson); }
        catch (JsonException) { return null; }
    }

    public static SubagentSummary[] AgentSummaries(string parent, IEnumerable<StoredConversation> conversations,
        IReadOnlySet<string> running) => conversations.Where(c => SqliteConversationStore.AgentParent(c) == parent)
        .Select(chat =>
        {
            var status = running.Contains(chat.Id) ? "running" : Field(chat, "subagentResultStatus") ?? "idle";
            var result = status == "failed" ? CompletionOf(chat) : null;
            return new SubagentSummary(chat.Id, chat.Title, chat.ModelId, parent, status, result?.ErrorText, result?.ErrorCode);
        }).ToArray();

    // Android WebUiSubagents.forwardSubagents: a child conversation lists its siblings under the
    // parent it belongs to, and a top-level conversation lists its own children.
    internal static (string? Parent, string Owner) SubagentScope(StoredConversation conversation) =>
        SqliteConversationStore.AgentParent(conversation) is { } parent ? (parent, parent) : (null, conversation.Id);

    private IEnumerable<AgentTool> SubagentTools(string id)
    {
        var models = AgentModels();
        var recommendation = RecommendedAgentModel is { } model && models.Contains(model) ? $" Recommended model ID: {model} (hint only)." : "";
        AgentTool Tool(string name, string description, string schema) =>
            new(name, description, new(schema), (args, owner, ct) => ExecuteSubagentAsync(id, models, name, args, owner, ct));
        const string target = """{"type":"object","properties":{"agent_id":{"type":"string"}},"required":["agent_id"]}""";
        yield return Tool("agent_spawn", "Start an isolated subagent asynchronously. Include all necessary context in task. Required model_id must be one of " +
            JsonSerializer.Serialize(models) + "." + recommendation,
            """{"type":"object","properties":{"name":{"type":"string"},"model_id":{"type":"string"},"task":{"type":"string"}},"required":["name","model_id","task"]}""");
        yield return Tool("agent_send_message", "Queue a follow-up for an owned subagent without interrupting its current work.",
            """{"type":"object","properties":{"agent_id":{"type":"string"},"message":{"type":"string"}},"required":["agent_id","message"]}""");
        yield return Tool("agent_wait", "Wait for selected subagents (all if omitted) and return their undelivered results. Default 300000 ms.",
            """{"type":"object","properties":{"agent_ids":{"type":"array","items":{"type":"string"}},"timeout_ms":{"type":"integer","minimum":1,"maximum":300000}}}""");
        yield return Tool("agent_list", "List this conversation's subagents, status and any errors.", """{"type":"object","properties":{}}""");
        yield return Tool("agent_stop", "Stop the selected active subagent and wait for durable settlement.", target);
        if (SubagentDeletionEnabled)
            yield return Tool("agent_delete", "Delete an idle subagent with no queued messages or undelivered result. Use agent_wait first.", target);
    }

    private async Task<AgentToolResult> ExecuteSubagentAsync(string parent, string[] models,
        string tool, JsonElement args, RunEffectIdentity? owner, CancellationToken ct)
    {
        if (owner == null || owner.ConversationId != parent) return new("Missing active parent run.", true);
        var session = Host.OpenConversation(parent);
        Task<T> Authorized<T>(Func<T> action) => session.InvokeAsync(() =>
        {
            if (!session.OwnsToolBatch(owner) || !SubagentsEnabled || DisabledGroups(ChatSettings(parent)).Contains("subagent"))
                throw new InvalidOperationException("Subagent access is disabled or this pass is over.");
            Store.RequireAgentOwner(owner);
            session.OnSettled = QueueAgentDelivery;
            return action();
        }, ct);
        string Required(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new ArgumentException(key + " is required.");
        StoredConversation Child(string id) => Store.ReadChatHeader(id) is { } chat && SqliteConversationStore.AgentParent(chat) == parent
            ? chat : throw new InvalidOperationException("Subagent does not belong to this conversation.");
        static AgentToolResult Json(object value) => new(JsonSerializer.Serialize(value, ToolJson));

        try
        {
            if (tool == "agent_list")
                return await Authorized(() => Json(AgentSummaries(parent, Store.ReadAgents(parent), ReadGeneratingConversations())));
            if (tool == "agent_wait")
            {
                var ids = args.TryGetProperty("agent_ids", out var array) ? array.Deserialize<string[]>() : null;
                var selected = await Authorized(() => ids is { Length: > 0 } ? ids.Distinct().Select(Child).ToArray() : Store.ReadAgents(parent));
                var timeout = args.TryGetProperty("timeout_ms", out var ms) ? Math.Clamp(ms.GetInt64(), 1, 300000) : 300000;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromMilliseconds(timeout));
                try
                {
                    foreach (var child in selected)
                    {
                        var worker = Host.OpenConversation(child.Id);
                        while (await worker.InvokeAsync(() => worker.CurrentCompletion, budget.Token) is { } current)
                            await current.WaitAsync(budget.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                return await Authorized(() =>
                {
                    var busy = ReadGeneratingConversations();
                    var results = PendingResults(selected.Select(c => Child(c.Id)), busy);
                    return Json(new { subagent_receipts = results.ToDictionary(pair => pair.Key, pair => pair.Value.Id),
                        results = results.Select(pair => new { agent_id = pair.Key, pair.Value.Status, pair.Value.Text,
                            error = pair.Value.ErrorText, error_code = pair.Value.ErrorCode }) });
                });
            }
            var spawn = tool == "agent_spawn";
            string id = spawn ? Guid.NewGuid().ToString("N") : Required("agent_id");
            var childChat = await Authorized(() => spawn ? null : Child(id));
            if (tool == "agent_stop")
            {
                var worker = Host.OpenConversation(id);
                await worker.StopAsync(ct).ConfigureAwait(false);
                return new("Subagent stopped");
            }
            if (tool == "agent_delete")
            {
                if (!SubagentDeletionEnabled) return new("Deleting subagents is disabled.", true);
                var deletingAgent = Host.OpenConversation(id);
                bool removed = await deletingAgent.MutateIdleGraphAsync(() =>
                {
                    var child = Child(id);
                    if (ReadGeneratingConversations().Contains(id)) throw new InvalidOperationException("The subagent is busy.");
                    if (Field(child, "subagentResultId") != Field(child, "subagentDeliveredResultId"))
                        throw new InvalidOperationException("Call agent_wait to receive the result before deleting.");
                    ct.ThrowIfCancellationRequested();
                    Store.RequireAgentOwner(owner);
                    if (!Store.DeleteConversation(child)) return false;
                    deletingAgent.SealDeletedGraph();
                    return true;
                }, ct);
                if (!removed) return new("The subagent no longer exists.", true);
                await FinishDeletionAsync([deletingAgent]).ConfigureAwait(false);
                return new("Subagent deleted");
            }

            var modelId = spawn ? Required("model_id") : childChat!.ModelId!;
            var input = Required(spawn ? "task" : "message");
            if (spawn && (!models.Contains(modelId) || !AgentModels().Contains(modelId)) || ReadChatModels(modelId).Configuration is not { } model)
                return new("Choose a currently allowed model_id from the tool description.", true);
            var title = spawn ? Required("name").Trim() : "";
            var reserved = await Authorized(() =>
            {
                var acquired = Host.AgentSlots!.Reserve(parent, id);
                try
                {
                    if (spawn) Store.CreateAgent(owner, id, title, modelId, SubagentTotal);
                }
                catch { if (acquired) Host.AgentSlots.Release(id); throw; }
                return acquired;
            });
            bool queued = false;
            try
            {
                var target = Host.OpenConversation(id);
                var accepted = await target.InvokeAsync(() =>
                {
                    Child(id);
                    reserved |= Host.AgentSlots!.Reserve(parent, id);
                    target.OnSettled = _ => QueueAgentDelivery(parent);
                    // Android SubagentMessageQueue: a child instruction carries the Subagent source.
                    var body = new JsonObjectPayload(new JsonObject { ["text"] = input,
                        ["source"] = MessageSource.Encode(MessageSource.Subagent)! }.ToJsonString());
                    var queueId = EnqueueAgentInput(target, model, body);
                    queued = true;
                    target.DrainAgentInput();
                    return (queueId, target.CurrentAcceptance);
                }).ConfigureAwait(false);
                if (accepted.CurrentAcceptance is { } admission && !await admission.ConfigureAwait(false))
                    throw new InvalidOperationException("Subagent input was not accepted.");
                return spawn ? Json(new { agent_id = id, status = "started" }) :
                    Json(new { agent_id = id, status = "queued", queued_item_id = accepted.queueId });
            }
            finally
            {
                if (!queued && reserved) Host.AgentSlots!.Release(id);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException)
        {
            return new(error.Message, true);
        }
    }

    private static Dictionary<string, AgentResult> PendingResults(IEnumerable<StoredConversation> children, IReadOnlySet<string> busy)
    {
        var results = new Dictionary<string, AgentResult>();
        foreach (var child in children)
            if (!busy.Contains(child.Id) && CompletionOf(child) is { } result && result.Id == Field(child, "subagentResultId")
                && result.Id != Field(child, "subagentDeliveredResultId")) results[child.Id] = result;
        return results;
    }

    private string? EnqueueAgentInput(ConversationRuntime session, OpenAiChatConfiguration selected, JsonObjectPayload input,
        string? child = null, string? result = null)
    {
        var id = session.ConversationId;
        OpenAiChatConfiguration Current() => ReadChatModels(Store.ReadConversationModel(id) ?? selected.Model).Configuration
            ?? throw new InvalidOperationException("The conversation model is unavailable.");
        PreparedGuidance Prepare(JsonObjectPayload value)
        {
            var config = Current();
            return generation.Prepare(BuildRequest(id, value, config, null), ResolveInstructions(config, id), Tools(id, config));
        }
        return session.QueueAgentInput(input, Prepare,
            CompactEnabledByDefaultOrSetting ? () => PrepareAutomaticCompactAsync(id, Current()) : null,
            child, result);
    }

    // Both the parent and child signal on release. The parent's mailbox serializes
    // delivery with normal sends. Receipts are consumed only by durable admission.
    private void QueueAgentDelivery(string parent)
    {
        if (Volatile.Read(ref exiting) != 0) return;
        _ = DeliverAgentResultsAsync(parent);
    }

    private async Task DeliverAgentResultsAsync(string parent)
    {
        try
        {
            var session = Host.OpenConversation(parent);
            await session.InvokeAsync(() =>
            {
                if (Volatile.Read(ref exiting) != 0 || !SubagentsEnabled ||
                    DisabledGroups(ChatSettings(parent)).Contains("subagent") || Store.ReadChatHeader(parent) is not { } chat ||
                    SqliteConversationStore.AgentParent(chat) != null) return false;
                var results = PendingResults(Store.ReadAgents(parent), ReadGeneratingConversations());
                if (results.Count == 0 || chat.ModelId == null || ReadChatModels(chat.ModelId).Configuration is not { } config) return false;
                var added = false;
                foreach (var (child, result) in results)
                {
                    var text = "Subagent results:\n" + JsonSerializer.Serialize(new
                        { agent_id = child, result.Status, result.Text, error = result.ErrorText, error_code = result.ErrorCode }, ToolJson);
                    var title = Store.ReadChatHeader(child)?.Title ?? child;
                    // Android SubagentCompletionQueueDelivery: the snapshot rides on the exact
                    // completion receipt so the bubble never reads a status authority.
                    var source = MessageSource.Encode(new MessageSource(MessageSource.SubagentKind,
                        SubagentResults: new Dictionary<string, string> { [child] = result.Id },
                        SubagentResult: new MessageSourceSubagentResult(title, result.Status, result.ErrorText, result.ErrorCode)))!;
                    var input = new JsonObjectPayload(new JsonObject { ["text"] = text, ["source"] = source,
                        ["subagentReceipts"] = new JsonObject { [child] = result.Id } }.ToJsonString());
                    added |= EnqueueAgentInput(session, config, input, child, result.Id) != null;
                }
                if (added) session.DrainAgentInput();
                return added;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or JsonException)
        {
            // Import, shutdown or a changed configuration defers delivery. The result remains undelivered.
        }
    }
}
