using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;
using static Agora.Execution.StoredToolPayload;

namespace Agora.Execution;

internal delegate string? SubagentQueue(ConversationRuntime session, OpenAiChatConfiguration model,
    JsonObjectPayload input, string? child = null, string? result = null);

internal sealed class SubagentToolSet(RuntimeHost host, SqliteConversationStore store, SubagentPolicy policy,
    Func<ConversationTreeDeletion> deletion, SubagentQueue enqueue, Func<bool> stopping)
{
    internal SubagentPolicy Policy { get; } = policy;

    internal IReadOnlySet<string> ReadGeneratingConversations()
    {
        var running = host.ReadActiveConversations();
        var slots = host.AgentSlots!.Snapshot();
        return slots.Length == 0 ? running : running.Concat(slots).ToHashSet(StringComparer.Ordinal);
    }

    internal IEnumerable<AgentTool> Definitions(string id)
    {
        var models = Policy.AgentModels();
        var recommendation = Policy.RecommendedAgentModel is { } model && models.Contains(model) ? $" Recommended model ID: {model} (hint only)." : "";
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
        if (Policy.SubagentDeletionEnabled)
            yield return Tool("agent_delete", "Delete an idle subagent with no queued messages or undelivered result. Use agent_wait first.", target);
    }

    private async Task<AgentToolResult> ExecuteSubagentAsync(string parent, string[] models,
        string tool, JsonElement args, RunEffectIdentity? owner, CancellationToken ct)
    {
        if (owner == null || owner.ConversationId != parent) return new("Missing active parent run.", true);
        var session = host.OpenConversation(parent);
        Task<T> Authorized<T>(Func<T> action) => session.InvokeAsync(() =>
        {
            if (!session.OwnsToolBatch(owner) || !Policy.Allowed(parent))
                throw new InvalidOperationException("Subagent access is disabled or this pass is over.");
            store.RequireAgentOwner(owner);
            session.OnSettled = QueueAgentDelivery;
            return action();
        }, ct);
        string Required(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new ArgumentException(key + " is required.");
        StoredConversation Child(string id) => RequireChild(parent, id);

        try
        {
            if (tool == "agent_list")
                return await Authorized(() => Json(SubagentResults.AgentSummaries(parent, store.ReadAgents(parent), ReadGeneratingConversations())));
            if (tool == "agent_wait")
            {
                var ids = args.TryGetProperty("agent_ids", out var array) ? array.Deserialize<string[]>() : null;
                var selected = await Authorized(() => ids is { Length: > 0 } ? ids.Distinct().Select(Child).ToArray() : store.ReadAgents(parent));
                await WaitForChildrenAsync(selected, args, ct).ConfigureAwait(false);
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
                var worker = host.OpenConversation(id);
                await worker.StopAsync(ct).ConfigureAwait(false);
                return new("Subagent stopped");
            }
            if (tool == "agent_delete")
            {
                if (!Policy.SubagentDeletionEnabled) return new("Deleting subagents is disabled.", true);
                return await DeleteAsync(id, owner, ct).ConfigureAwait(false);
            }

            var modelId = spawn ? Required("model_id") : childChat!.ModelId!;
            var input = Required(spawn ? "task" : "message");
            if (spawn && (!models.Contains(modelId) || !Policy.AgentModels().Contains(modelId)) || Policy.Model(modelId) is not { } model)
                return new("Choose a currently allowed model_id from the tool description.", true);
            var title = spawn ? Required("name").Trim() : "";
            var reserved = await Authorized(() =>
            {
                var acquired = host.AgentSlots!.Reserve(parent, id);
                try
                {
                    if (spawn) store.CreateAgent(owner, id, title, modelId, Policy.SubagentTotal);
                }
                catch { if (acquired) host.AgentSlots.Release(id); throw; }
                return acquired;
            });
            return await SubmitAsync(parent, id, spawn, model, input, reserved).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException)
        {
            return new(error.Message, true);
        }
    }

    private StoredConversation RequireChild(string parent, string id) => store.ReadChatHeader(id) is { } chat && SqliteConversationStore.AgentParent(chat) == parent
        ? chat : throw new InvalidOperationException("Subagent does not belong to this conversation.");

    private static AgentToolResult Json(object value) => new(JsonSerializer.Serialize(value, ToolJson));

    private async Task WaitForChildrenAsync(StoredConversation[] selected, JsonElement args, CancellationToken ct)
    {
        var timeout = args.TryGetProperty("timeout_ms", out var ms) ? Math.Clamp(ms.GetInt64(), 1, 300000) : 300000;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(timeout));
        try
        {
            foreach (var child in selected)
            {
                var worker = host.OpenConversation(child.Id);
                while (await worker.InvokeAsync(() => worker.CurrentCompletion, budget.Token) is { } current)
                    await current.WaitAsync(budget.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A bounded wait returns the results available at the deadline.
        }
    }

    private async Task<AgentToolResult> DeleteAsync(string id, RunEffectIdentity owner, CancellationToken ct)
    {
        var deletingAgent = host.OpenConversation(id);
        bool removed = await deletingAgent.MutateIdleGraphAsync(() =>
        {
            var child = RequireChild(owner.ConversationId, id);
            if (ReadGeneratingConversations().Contains(id)) throw new InvalidOperationException("The subagent is busy.");
            if (Field(child, "subagentResultId") != Field(child, "subagentDeliveredResultId"))
                throw new InvalidOperationException("Call agent_wait to receive the result before deleting.");
            ct.ThrowIfCancellationRequested();
            store.RequireAgentOwner(owner);
            if (!store.DeleteConversation(child)) return false;
            deletingAgent.SealDeletedGraph();
            return true;
        }, ct);
        if (!removed) return new("The subagent no longer exists.", true);
        await deletion().FinishDeletionAsync([deletingAgent]).ConfigureAwait(false);
        return new("Subagent deleted");
    }

    private async Task<AgentToolResult> SubmitAsync(string parent, string id, bool spawn,
        OpenAiChatConfiguration model, string input, bool reserved)
    {
        bool queued = false;
        try
        {
            var target = host.OpenConversation(id);
            var accepted = await target.InvokeAsync(() =>
            {
                RequireChild(parent, id);
                reserved |= host.AgentSlots!.Reserve(parent, id);
                target.OnSettled = _ => QueueAgentDelivery(parent);
                // Android SubagentMessageQueue: a child instruction carries the Subagent source.
                var body = new JsonObjectPayload(new JsonObject { ["text"] = input,
                    ["source"] = MessageSource.Encode(MessageSource.Subagent)! }.ToJsonString());
                var queueId = enqueue(target, model, body);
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
            if (!queued && reserved) host.AgentSlots!.Release(id);
        }
    }

    // Both the parent and child signal on release. The parent's mailbox serializes
    // delivery with normal sends. Receipts are consumed only by durable admission.
    internal void QueueAgentDelivery(string parent)
    {
        if (stopping()) return;
        _ = DeliverAgentResultsAsync(parent);
    }

    private async Task DeliverAgentResultsAsync(string parent)
    {
        try
        {
            var session = host.OpenConversation(parent);
            await session.InvokeAsync(() =>
            {
                if (stopping() || !Policy.Allowed(parent) || store.ReadChatHeader(parent) is not { } chat ||
                    SqliteConversationStore.AgentParent(chat) != null) return false;
                var results = SubagentResults.PendingResults(store.ReadAgents(parent), ReadGeneratingConversations());
                if (results.Count == 0 || chat.ModelId == null || Policy.Model(chat.ModelId) is not { } config) return false;
                var added = false;
                foreach (var (child, result) in results)
                {
                    var title = store.ReadChatHeader(child)?.Title ?? child;
                    var input = SubagentResults.Delivery(child, result, title);
                    added |= enqueue(session, config, input, child, result.Id) != null;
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
