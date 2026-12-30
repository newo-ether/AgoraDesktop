using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using static Agora.Execution.StoredToolPayload;
using Agora.Storage;

namespace Agora.Execution;

public sealed record SubagentSummary(string Id, string Title, string? ModelId, string ParentConversationId,
    string Status, string? ErrorText = null, string? ErrorCode = null);

public sealed partial class DesktopRuntime
{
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

    private ConversationTreeDeletion TreeDeletion => new(Host, Store, Automation, StopLoop, ForgetDraft);

    internal Task DeleteTreeAsync(StoredConversation expected, BranchDeletion? branch) =>
        TreeDeletion.DeleteTreeAsync(expected, branch);

    private void ForgetDraft(string id)
    {
        GenerationDrafts.Forget(id);
        draftControls.TryRemove(id, out _);
        draftSystemPrompts.TryRemove(id, out _);
    }

    AgentLimitSettings IAgentSettings.Limits => new(Settings, Host.AgentSlots!);
    public void SetAgentLimits(int total, int concurrent) => ((IAgentSettings)this).Limits.Set(total, concurrent);

    public bool SubagentsEnabled => ReadSwitch("subagentToolsEnabled", false);
    public bool SubagentDeletionEnabled => ReadSwitch("subagentDeleteEnabled", false);
    public int SubagentTotal => SettingInt(Settings.Read().Element, "subagentMaxTotal", 16, 1, 16);
    public int SubagentConcurrent => AgentLimitSettings.Limits(Settings.Read().Element).Concurrent;
    public bool GroupSubagents => Text(ProviderRoot(), "subagentCapsuleDisplayMode") != "individual";
    public string? RecommendedAgentModel => Text(ProviderRoot(), "subagentRecommendedModel");

    public string[] AgentModels()
    {
        var selected = (ProviderRoot()["subagentEnabledModels"] as JsonArray)?.OfType<JsonValue>()
            .Select(node => node.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (selected is not { Count: > 0 }) return [];
        return ReadChatModels(null).Choices.Select(m => m.Reference.Prefixed).Where(selected.Contains).Distinct().ToArray();
    }

    public static SubagentSummary[] AgentSummaries(string parent, IEnumerable<StoredConversation> conversations,
        IReadOnlySet<string> running) => SubagentResults.AgentSummaries(parent, conversations, running);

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
                    var results = SubagentResults.PendingResults(selected.Select(c => Child(c.Id)), busy);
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
                await TreeDeletion.FinishDeletionAsync([deletingAgent]).ConfigureAwait(false);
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

    private string? EnqueueAgentInput(ConversationRuntime session, OpenAiChatConfiguration selected, JsonObjectPayload input,
        string? child = null, string? result = null)
    {
        var id = session.ConversationId;
        OpenAiChatConfiguration Current() => Guidance.ResolveSelection(selected, model => ReadChatModels(model));
        PreparedGuidance Prepare(JsonObjectPayload value, DraftConsumption? _, IReadOnlySet<string>? denied)
        {
            var config = Current();
            return generation.Prepare(BuildRequest(id, value, config, null), ResolveInstructions(config, id), BuildTools(id, config, false, denied));
        }
        return session.QueueAgentInput(input, Prepare,
            CompactEnabledByDefaultOrSetting ? () => PrepareAutomaticCompactAsync(id, Current()) : null,
            child, result, DisabledGroups(ChatSettings(id)));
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
                var results = SubagentResults.PendingResults(Store.ReadAgents(parent), ReadGeneratingConversations());
                if (results.Count == 0 || chat.ModelId == null || ReadChatModels(chat.ModelId).Configuration is not { } config) return false;
                var added = false;
                foreach (var (child, result) in results)
                {
                    var title = Store.ReadChatHeader(child)?.Title ?? child;
                    var input = SubagentResults.Delivery(child, result, title);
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
