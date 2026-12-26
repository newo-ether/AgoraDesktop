using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class FiloSession : IDisposable
{
    private readonly DesktopRuntime runtime;
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly ConcurrentDictionary<string, StreamingCheckpointUpdate> streaming = new();
    internal FiloSession(DesktopRuntime runtime)
    {
        this.runtime = runtime;
        runtime.StreamingCheckpoint += Update;
    }

    private void Update(StreamingCheckpointUpdate value)
    {
        if (streaming.Count >= 32 && !streaming.ContainsKey(value.ConversationId)) streaming.Clear();
        streaming[value.ConversationId] = value;
    }
    public void Dispose()
    {
        runtime.StreamingCheckpoint -= Update;
        mutations.Dispose();
    }

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static object Row(StoredConversation row) => new
    {
        row.Id, row.Title, parentId = SqliteConversationStore.AgentParent(row), cwd = "", updatedAt = row.LastUpdated / 1000
    };

    private object Page(DurableGraphSnapshot graph, string? cursor)
    {
        var rows = DesktopRuntime.SelectedMessages(graph);
        int end = string.IsNullOrEmpty(cursor) ? rows.Count : rows.ToList().FindIndex(m => m.Id == cursor);
        if (end < 0) throw new InvalidOperationException();
        var start = Math.Max(0, end - 48);
        var run = graph.Runs.LastOrDefault(r => r.IsLive);
        var id = graph.Conversation.Id;
        streaming.TryGetValue(id, out var update);
        if (run == null && update != null) streaming.TryRemove(new(id, update));
        var model = runtime.ReadChatModels(graph.Conversation.ModelId, true);
        return new
        {
            nextCursor = start > 0 ? rows[start].Id : null,
            messages = rows.Skip(start).Take(end - start).Select(row =>
            {
                var user = row.Role == StoredMessageRole.User;
                var payload = row.Payload.Element;
                var patch = run?.Id == row.RunId && update?.MessageId == row.Id ? update.Patch : null;
                return new
                {
                    row.Id, turnId = row.RunId, nativeId = row.Id, row.Timestamp,
                    role = user ? "user" : "assistant", error = row.Role == StoredMessageRole.Error,
                    clientId = user ? Text(payload, "filoClientId") : null,
                    text = (patch == null ? null : Text(patch.Element, "text")) ?? Text(payload, "text") ?? ""
                };
            }).ToArray(),
            runtime = new
            {
                status = run == null ? "idle" : "active", activeTurnId = run?.Id,
                completedTurnId = graph.Runs.LastOrDefault(r => !r.IsLive)?.Id,
                model = model.Selected?.Reference.Prefixed
            }
        };
    }

    internal async Task<object> DispatchAsync(JsonElement command, CancellationToken token)
    {
        var op = Text(command, "op");
        var cursor = Text(command, "cursor");
        if (op == "info") return new { version = 1 };
        if (op == "models")
        {
            var models = runtime.ReadChatModels(null, true);
            return new { models = models.Choices.Select(m => new { id = m.Reference.Prefixed,
                name = m.Label, isDefault = models.Selected?.Reference == m.Reference }) };
        }
        if (op == "list")
        {
            var rows = runtime.ReadChatCatalog();
            var from = string.IsNullOrEmpty(cursor) ? 0 : rows.ToList().FindIndex(row => row.Id == cursor);
            if (from < 0) throw new InvalidOperationException();
            return new { sessions = rows.Skip(from).Take(50).Select(Row),
                nextCursor = from + 50 < rows.Count ? rows[from + 50].Id : null };
        }
        string id = Text(command, "id") ?? "";
        DurableGraphSnapshot Existing()
        {
            if (!runtime.ReadChatCatalog().Any(c => c.Id == id)) throw new InvalidOperationException();
            return runtime.Store.ReadSnapshot(id) ?? throw new InvalidOperationException();
        }
        if (op == "page") return Page(Existing(), cursor);
        await mutations.WaitAsync(token);
        try
        {
            var graph = op == "create" ? null : Existing();
            if (op == "stop")
            {
                var turn = Text(command, "turnId") ?? throw new InvalidOperationException();
                if (await runtime.Host.OpenConversation(id).StopExpectedAsync(turn, token) == null)
                    throw new InvalidOperationException();
                return new { accepted = true };
            }
            if (op == "rename")
            {
                if (!await runtime.RenameChatAsync(graph!.Conversation, Text(command, "title")!, token))
                    throw new InvalidOperationException();
                return Row(Existing().Conversation);
            }
            var selected = Text(command, "model");
            var models = runtime.ReadChatModels(selected ?? graph?.Conversation.ModelId, true);
            var config = models.Configuration ?? throw new InvalidOperationException();
            if (op == "settings")
            {
                if (selected == null || models.Selected?.Reference.Prefixed != selected) throw new InvalidOperationException();
                await runtime.SelectConversationModelAsync(graph!.Conversation, models.Selected.Reference);
                return new { accepted = true };
            }
            if (op == "compact")
            {
                var options = runtime.ReadContextOptions();
                var compact = runtime.CompactConfiguration(config, options.Model, options.PreserveSystemPrompt);
                if (await runtime.CompactAsync(id, compact, options.RetainCount, options.Prompt, options.PreserveSystemPrompt, token) == null)
                    throw new InvalidOperationException();
                return new { accepted = true };
            }
            if (op is not ("send" or "create")) throw new InvalidOperationException();
            var client = Text(command, "clientId") ?? throw new InvalidOperationException();
            var text = Text(command, "text") ?? throw new InvalidOperationException();
            ArgumentException.ThrowIfNullOrWhiteSpace(client);
            if (op == "create")
            {
                // A retry after a lost receipt (including after restart) must
                // never start a second conversation for the same draft.
                var bytes = System.Text.Encoding.UTF8.GetBytes("filo-create/" + client);
                id = new Guid(System.Security.Cryptography.SHA256.HashData(bytes).AsSpan(0, 16)).ToString("N");
                if (runtime.Store.ReadSnapshot(id) != null) throw new InvalidOperationException();
            }
            if (graph?.Messages.Any(m => m.Role == StoredMessageRole.User &&
                Text(m.Payload.Element, "filoClientId") == client) == true) throw new InvalidOperationException();
            var receipt = await runtime.SendRemoteAsync(id, text, client, config, graph != null, token);
            return new { clientId = client, turnId = receipt, session = Row(Existing().Conversation) };
        }
        finally { mutations.Release(); }
    }
}

public sealed partial class DesktopRuntime
{
    internal async Task<string> SendRemoteAsync(string id, string text, string client,
        OpenAiChatConfiguration config, bool existing, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var input = new JsonObjectPayload(JsonSerializer.Serialize(new { text, filoClientId = client }));
        var request = BuildRequest(id, input, config, null);
        if (existing != (request.NewConversation == null)) throw new InvalidOperationException();
        var run = await generation.SendAsync(Host.OpenConversation(id), request, ResolveInstructions(config, id),
            token, Tools(id, config)) ?? throw new InvalidOperationException();
        if (!await run.Acceptance) throw new InvalidOperationException();
        return run.Identity.RunId!;
    }
}
