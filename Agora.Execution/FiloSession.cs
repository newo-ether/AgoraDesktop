using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession : IDisposable
{
    private readonly DesktopRuntime runtime;
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly ConcurrentDictionary<string, StreamingCheckpointUpdate> streaming = new();
    private readonly string? uploadDirectory;
    internal FiloSession(DesktopRuntime runtime, string? uploadDirectory = null)
    {
        this.runtime = runtime;
        this.uploadDirectory = uploadDirectory;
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

    // Exact labels from AgoraDesktop/Assets/strings.json. A saved placeholder
    // can predate a language change, so recognize every supported translation.
    internal static readonly FrozenSet<string> NewChatTitles = new[]
    {
        "New Chat", "新对话", "新對話", "Nuevo chat", "Nouvelle discussion", "Neuer Chat",
        "Новый чат", "Nova conversa", "新しいチャット", "새 채팅", "Nowa rozmowa", "محادثة جديدة", "Trò chuyện mới"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static object Row(StoredConversation row) => new
    {
        row.Id, row.Title, parentId = SqliteConversationStore.AgentParent(row), cwd = "", updatedAt = row.LastUpdated / 1000
    };

    private StoredConversation? ReadChatHeader(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var row = runtime.Store.ReadChatHeader(id);
        return row != null && runtime.IsChat(row) ? row : null;
    }

    private DurableGraphSnapshot? ReadChatGraph(string id)
    {
        // Never decode task history. Check the graph's own header as well,
        // since a concurrent restore may have replaced the preflight row.
        if (ReadChatHeader(id) == null) return null;
        return VerifiedGraph(id, runtime.Store.ReadSnapshot(id));
    }

    private DurableGraphSnapshot? VerifiedGraph(string id, DurableGraphSnapshot? graph) =>
        graph != null && graph.Conversation.Id == id && runtime.IsChat(graph.Conversation) ? graph : null;

    internal async Task<object> PageAsync(string id, string? cursor, CancellationToken token,
        Func<string, DurableGraphSnapshot?> readSnapshot)
    {
        if (ReadChatHeader(id) == null) throw new InvalidOperationException();
        // A slow snapshot may finish after a later page or a settings mutation.
        // Reserve the head's position before reading any graph content. History
        // pages never participate in live context sampling.
        var sampleRequest = string.IsNullOrEmpty(cursor) ? usage.Begin(id) : default;
        // A claimed batch disappears from the local queue before the write.
        // Capture previews first, then resolve their run IDs against this exact
        // graph so a page contains either the preview or its durable input.
        var pending = string.IsNullOrEmpty(cursor) ? await runtime.Host.ReadManualQueueAsync(id) : null;
        token.ThrowIfCancellationRequested();
        var graph = VerifiedGraph(id, readSnapshot(id)) ?? throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        var path = new ChatPath(graph);
        var run = graph.Runs.LastOrDefault(r => r.IsLive);
        if (streaming.TryGetValue(id, out var update))
        {
            // Use the same in-flight projection as the desktop window for both
            // the displayed body and the context meter. Never patch another run.
            var row = graph.Messages.FirstOrDefault(m => m.Id == update.MessageId);
            if (row != null && run != null && row.RunId == run.Id && path.Patch(update, out _) is { } live)
            {
                path = live;
                graph = live.Graph;
            }
            else if (row != null && row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error)
                streaming.TryRemove(new(id, update));
        }
        var rows = path.Visible;
        int end = string.IsNullOrEmpty(cursor) ? rows.Count : rows.ToList().FindIndex(m => m.Id == cursor);
        if (end < 0) throw new InvalidOperationException();
        var start = Math.Max(0, end - 48);
        var model = runtime.ReadChatModels(graph.Conversation.ModelId, true);
        var version = ActionVersion(graph);
        var names = runtime.ReadModelNames();
        var plan = DesktopRuntime.ReadPlan(graph.Conversation);
        var sample = string.IsNullOrEmpty(cursor) ? await EstimateAsync(path, model.Configuration, run != null, token, sampleRequest) : null;
        var (options, composer) = runtime.FiloControls(model.Configuration, graph.Conversation, string.IsNullOrEmpty(cursor));
        return new
        {
            agents = string.IsNullOrEmpty(cursor) ? Agents(id) : null,
            queued = pending == null ? null : QueuedMessage.AtSnapshot(pending, graph)
                .Select(item => new { item.Id, clientId = item.ClientId ?? "", item.Text, item.AttachmentCount, item.Removable }).ToArray(),
            nextCursor = start > 0 ? rows[start].Id : null,
            messages = rows.Skip(start).Take(end - start).SelectMany(row =>
            {
                return Project(DesktopRuntime.ResolveDisplayMessage(graph, row),
                    Describe(path, row, version, model.Configuration != null),
                    row.ModelName == null ? null : names.Label(row.ModelName));
            }).ToArray(),
            runtime = new
            {
                status = run == null ? "idle" : "active", activeTurnId = run?.Id,
                title = graph.Conversation.Title, plan = plan.Todos, plan.Goal,
                contextTokens = sample == null ? (long?)null : Math.Min(int.MaxValue, sample.EstimatedTokens),
                contextWindow = sample?.TokenBudget ?? runtime.EffectiveContextWindow(id, model.Configuration),
                contextBreakdown = sample == null ? null : new
                {
                    sample.SystemTokens, sample.ToolTokens, sample.MessageTokens,
                    sample.CompactEnabled, sample.CompactThresholdPercent
                },
                composer,
                activeTurnHasUserMessage = run != null && rows.Any(m => m.RunId == run.Id && m.Role == StoredMessageRole.User),
                compacting = run != null && rows.Any(m => m.RunId == run.Id && m.Id.StartsWith("compact_", StringComparison.Ordinal)
                    && m.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error or StoredMessageStatus.Stopped)),
                question = PendingPrompt(id, run?.Id)?.Describe(),
                completedTurnId = graph.Runs.LastOrDefault(r => !r.IsLive)?.Id,
                model = model.Selected?.Reference.Prefixed, effort = options.Effort,
                serviceTier = options.Tier, serviceTierKnown = true
            }
        };
    }

    internal async Task<object> DispatchAsync(JsonElement command, CancellationToken token, Func<bool>? stillEnabled = null)
    {
        token.ThrowIfCancellationRequested();
        runtime.RemoteServices.Stopping.ThrowIfCancellationRequested();
        var op = Text(command, "op");
        var cursor = Text(command, "cursor");
        if (op == "info")
        {
            if (command.TryGetProperty("includeInteractions", out var include) && include.ValueKind == JsonValueKind.True)
                return new { version = 1, statuses = PendingInteractions(token) };
            return new { version = 1 };
        }
        if (op == "models") return runtime.FiloModels();
        if (op == "statuses") return QueryStatuses(command, token);
        if (op == "list")
        {
            // Only Remote browsing hides drafts. Direct lookups, creation and the local catalog retain them.
            const int pageSize = 50;
            var rows = runtime.ReadRemoteSessions(token, new(pageSize + 1, cursor, NewChatTitles));
            var batch = rows.Take(pageSize).ToArray();
            token.ThrowIfCancellationRequested();
            return new { sessions = batch.Select(head => Row(head.Conversation)), statuses = Statuses(batch, token),
                nextCursor = rows.Count > pageSize ? rows[pageSize].Conversation.Id : null };
        }
        string id = Text(command, "id") ?? "";
        StoredConversation Header() => ReadChatHeader(id) ?? throw new InvalidOperationException();
        DurableGraphSnapshot Existing() => ReadChatGraph(id) ?? throw new InvalidOperationException();

        if (op == "page")
        {
            if (string.IsNullOrEmpty(cursor) && ReadChatHeader(id) != null)
                await runtime.Host.RecoverOpenedFamilyAsync(id, token);
            return await PageAsync(id, cursor, token, runtime.Store.ReadSnapshot);
        }
        if (op is "composer-tools" or "composer-preview")
        {
            var current = id.Length == 0 ? null : Header();
            var expected = Text(command, "model") ?? throw new InvalidOperationException();
            var resolved = runtime.ReadChatModels(current == null ? expected : current.ModelId, true);
            if (resolved.Selected?.Reference.Prefixed != expected || resolved.Configuration == null)
                throw new InvalidOperationException();
            if (op == "composer-preview")
                return await runtime.FiloComposerPreviewAsync(resolved.Configuration, current == null, command, token);
            return runtime.FiloTools(current?.Id, resolved.Configuration);
        }
        void CheckOwner()
        {
            token.ThrowIfCancellationRequested();
            runtime.RemoteServices.Stopping.ThrowIfCancellationRequested();
            if (stillEnabled != null && !stillEnabled()) throw new UnauthorizedAccessException();
        }
        if (op == "queue-remove") return await RemoveQueuedAsync(id, command, token, CheckOwner);
        if (op == "stop")
        {
            // The conversation mailbox owns run identity. A blocked credential
            // prompt, upload or another client's mutation must not delay Stop.
            CheckOwner();
            if (command.TryGetProperty("uploadIds", out _)) throw new InvalidDataException();
            var turn = Text(command, "turnId");
            if (string.IsNullOrWhiteSpace(turn)) throw new InvalidOperationException();
            _ = Header();
            CheckOwner();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, runtime.RemoteServices.Stopping);
            if (await runtime.Host.OpenConversation(id).StopExpectedAsync(turn, stop.Token) == null)
                throw new InvalidOperationException();
            return new { accepted = true };
        }
        await mutations.WaitAsync(token);
        try
        {
            // Authorization may have changed while another client held the
            // mutation gate. Recheck before reading any upload or mutating state.
            CheckOwner();
            using var files = op is "create-files" or "send-files"
                ? await FiloUploads.OpenAsync(command, uploadDirectory, token) : null;
            if (files != null)
            {
                CheckOwner();
                op = op == "create-files" ? "create" : "send";
            }
            else if (command.TryGetProperty("uploadIds", out _)) throw new InvalidDataException();
            if (op == "answer") return await AnswerAsync(Existing(), command);
            if (op == "message-action") return await MessageActionAsync(Existing(), command, token, CheckOwner);
            // Sends inspect previous client IDs. Other controls need only the
            // current header, even when the transcript spans many megabytes.
            var graph = op == "send" ? Existing() : null;
            var chat = op == "create" ? null : graph?.Conversation ?? Header();
            if (op == "rename")
            {
                if (!await runtime.RenameChatAsync(chat!, Text(command, "title")!, token))
                    throw new InvalidOperationException();
                return Row(Header());
            }
            var selected = Text(command, "model");
            var models = runtime.ReadChatModels(selected ?? chat?.ModelId, true);
            var config = models.Configuration ?? throw new InvalidOperationException();
            if (selected != null && models.Selected?.Reference.Prefixed != selected) throw new InvalidOperationException();
            if (op == "settings")
            {
                await runtime.PatchFiloControlsAsync(chat!, models.Selected!.Reference, command, token, CheckOwner);
                usage.Remove(id);
                return new { accepted = true };
            }
            if (op == "compact")
            {
                var options = runtime.ReadContextOptions();
                var compact = runtime.CompactConfiguration(config, options.Model, options.PreserveSystemPrompt);
                token.ThrowIfCancellationRequested();
                var run = await runtime.CompactAsync(id, compact, options.RetainCount, options.Prompt, options.PreserveSystemPrompt);
                await ExecutionRun.RequireAdmissionAsync(run);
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
                if (runtime.Store.ReadChatHeader(id) != null) throw new InvalidOperationException();
            }
            if (graph?.Messages.Any(m => m.Role == StoredMessageRole.User &&
                Text(m.Payload.Element, "filoClientId") == client) == true) throw new InvalidOperationException();
            var patchForDraft = graph == null ? runtime.FiloControlPatch(id, config, command, draft: true) : null;
            var receipt = await runtime.SendRemoteAsync(id, text, client, config, graph != null, token, patchForDraft, files, stillEnabled);
            if (receipt.Queued) return new { clientId = client, kind = "submitted_observed", state = "submitted",
                messageId = receipt.QueueId, turnId = "" };
            return new { clientId = client, turnId = receipt.Run!.Identity.RunId, session = Row(Header()) };
        }
        finally { mutations.Release(); }
    }
}

public sealed partial class DesktopRuntime
{
    internal async Task<SendReceipt> SendRemoteAsync(string id, string text, string client,
        OpenAiChatConfiguration config, bool existing, CancellationToken token, FiloControlChanges? initial = null,
        FiloUploads? files = null, Func<bool>? stillEnabled = null)
    {
        if (files == null) ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var staged = new List<string>();
        if (existing && initial != null) throw new InvalidOperationException();
        return await WithFiloDraftAsync(id, initial, SendAsync);
        async Task<SendReceipt> SendAsync()
        {
            try
            {
                var input = await RemoteInputAsync(id, config, files, text, staged, token);
                token.ThrowIfCancellationRequested();
                // Recheck the installation after potentially slow media preparation.
                // The mailbox only needs the lifetime token, never a filesystem lookup.
                if (stillEnabled != null && !stillEnabled()) throw new UnauthorizedAccessException();
                RemoteServices.Stopping.ThrowIfCancellationRequested();
                var receipt = await SendChatInputAsync(id, input, config, null, token, remote: new(client, existing));
                if (receipt.Queued)
                {
                    if (!existing || string.IsNullOrEmpty(receipt.QueueId)) throw new InvalidOperationException();
                }
                else await ExecutionRun.RequireAdmissionAsync(receipt.Run);
                return receipt;
            }
            finally { Store.EndRemotePreparation(staged); }
        }
    }
}
