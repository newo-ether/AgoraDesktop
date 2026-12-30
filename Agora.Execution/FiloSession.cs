using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using static Agora.Execution.FiloDownloads;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class FiloSession : IDisposable
{
    private readonly DesktopRuntime runtime;
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly ConcurrentDictionary<string, StreamingCheckpointUpdate> streaming = new();
    private readonly string? uploadDirectory;
    internal FiloSession(DesktopRuntime runtime, string? uploadDirectory = null)
    {
        this.runtime = runtime;
        downloads = new(runtime.Paths.Root);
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

    private readonly FiloDownloads downloads;
    internal Stream OpenAttachment(JsonElement command) => downloads.OpenAttachment(command, ReadChatGraph);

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

    private sealed record Part(int Slot, string Text, object? Activity = null, bool Error = false, string? ErrorCode = null,
        string? ImageReference = null);

    internal static object ToolActivity(JsonElement segment, long durationMs, StoredMessageStatus status)
    {
        var tool = ToolLabels.Resolve(segment);
        var state = tool.State switch
        {
            "FAILED" or "TIMED_OUT" => "failed",
            "STOPPED" => "stopped",
            "COMPLETED" or "EMPTY" or "BACKGROUND_RUNNING" => "succeeded",
            _ when status == StoredMessageStatus.Stopped => "stopped",
            _ when status == StoredMessageStatus.Error => "failed",
            _ when status == StoredMessageStatus.Success => "succeeded",
            _ => "running"
        };
        var detail = tool.RawResult ?? tool.RawStructuredResult ?? tool.RawTextResult;
        var progress = state == "running" && segment.TryGetProperty("toolProgressPercent", out var percent) &&
            percent.ValueKind == JsonValueKind.Number && percent.TryGetDouble(out double n) && double.IsFinite(n)
            ? Math.Clamp(n, 0, 100) / 100 : (double?)null;
        return new
        {
            type = "tool", toolName = tool.Name, state, durationMs, arguments = tool.RawArguments ?? "",
            // Keep display fields distinct from the model-facing text. Do not pass a provider trace,
            // native image path, or a complete persisted tool segment through the remote channel.
            displayName = Text(segment, "toolDisplayName"), target = Text(segment, "toolTarget"),
            displayState = tool.State switch
            {
                "CALLING" when state == "running" => "calling",
                "EMPTY" => "empty", "BACKGROUND_RUNNING" => "background_running",
                "TIMED_OUT" => "timed_out", _ => (string?)null
            },
            progressFraction = progress,
            resultText = tool.RawTextResult, structuredResult = tool.RawStructuredResult,
            result = state == "running" ? tool.LiveOutput ?? detail ?? "" : detail ?? tool.ErrorMessage ?? ""
        };
    }

    // Preserve interleaved answer and tool segments in native order. A visible
    // tool reference is expanded by ResolveDisplayMessage, never by exposing
    // the hidden provider request or its side-chain messages.
    internal IEnumerable<object> Project(StoredMessage row, Actions? actions, string? modelName)
    {
        var user = row.Role == StoredMessageRole.User;
        var files = user ? downloads.HistoryFiles(row) : null;
        var payload = row.Payload.Element;
        string? compact = row.Id.StartsWith("compact_", StringComparison.Ordinal) ? row.Status switch
        {
            StoredMessageStatus.Success => "completed",
            StoredMessageStatus.Stopped => "stopped",
            StoredMessageStatus.Error => "failed",
            _ => "running"
        } : null;
        var parts = new List<Part>();
        if (!user && compact == null && payload.TryGetProperty("segments", out var segments) &&
            segments.ValueKind == JsonValueKind.Array)
        {
            int slot = 0;
            foreach (var segment in segments.EnumerateArray())
            {
                slot++;
                if (segment.ValueKind != JsonValueKind.Object) continue;
                string content = Text(segment, "content") ?? "";
                long durationMs = segment.TryGetProperty("durationMs", out var duration) && duration.ValueKind == JsonValueKind.Number &&
                    duration.TryGetInt64(out var ms) ? Math.Max(ms, 0) : 0;
                switch (Text(segment, "type"))
                {
                    case "tool" or "hosted_tool":
                        parts.Add(new(slot, "", ToolActivity(segment, durationMs, row.Status),
                            ImageReference: downloads.ViewImage(row, segment, slot)?.Reference));
                        break;
                    case "thought" when content.Length > 0:
                        parts.Add(new(slot, content, new { type = "thought", durationMs }));
                        break;
                    case "answer" when content.Length > 0:
                        parts.Add(new(slot, content));
                        break;
                    case "error" when content.Length > 0:
                        parts.Add(new(slot, content, Error: true, ErrorCode: Text(segment, "errorCode")));
                        break;
                }
            }
        }
        // A compact marker has zero ordinary text on every gateway version.
        // Export only the same visible summary and error as the native detail sheet.
        var text = compact == null ? Text(payload, "text") ?? "" : "";
        var compactDetail = compact == null || user ? null : Text(payload, "text");
        if (!user && compact == "failed" &&
            (Text(payload, "statusDetail") ?? Text(payload, "error")) is { Length: > 0 } failure)
            compactDetail = string.IsNullOrWhiteSpace(compactDetail) ? failure : compactDetail + "\n\n" + failure;
        // A successful tool or a partial answer says nothing about how the reply ended.
        // The terminal marker belongs to the final display part, even if it has no text.
        var terminal = user || compact != null ? null :
            row.Status == StoredMessageStatus.Stopped ? "stopped" :
            row.Status == StoredMessageStatus.Error || row.Role == StoredMessageRole.Error ? "failed" : null;
        var retry = user || compact != null || row.Status is StoredMessageStatus.Stopped or
            StoredMessageStatus.Success or StoredMessageStatus.Error ? null : MessagePresentation.Retry(payload);
        if (parts.Count == 0 || text.Length > 0 && parts.All(part => part.Activity != null))
            parts.Add(new(0, text, Error: terminal == "failed" && !string.IsNullOrWhiteSpace(text)));
        // Like branch actions, statistics belong to one native message even when the
        // presentation contains several thought, tool and answer parts.
        var usage = row.Role == StoredMessageRole.Model && compact == null
            ? ProviderTokenUsage.FromPersisted(payload) : null;
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            yield return new
            {
                id = i == 0 ? row.Id : $"segment:{row.Id}:{part.Slot}", groupId = row.Id,
                turnId = row.RunId, nativeId = row.Id, row.Timestamp, modelName,
                role = user ? "user" : "assistant", error = part.Error || row.Role == StoredMessageRole.Error,
                askUserReply = user && MessageSource.Decode(Text(payload, "source")) is
                    { Kind: MessageSource.AskUserKind, AskUser.Count: > 0 },
                clientId = user ? Text(payload, "filoClientId") : null,
                part.Text, part.Activity, part.ErrorCode, compaction = compact, compactDetail,
                generationStatus = i == parts.Count - 1 ? terminal : null,
                retry = i == parts.Count - 1 ? retry : null,
                attachmentNames = files?.Names,
                imageLinks = part.ImageReference is { } image ? new[] { image } : files?.Images.Select(f => f.Reference),
                artifacts = files?.Downloads.Select(f => new { f.Name, f.Mime, f.Reference }),
                tokenUsage = i == parts.Count - 1 ? usage : null,
                actions = i == parts.Count - 1 ? actions : null
            };
        }
    }

    // Shell sequence numbers are process-local. Reconnecting to a restarted
    // desktop must not grant an unrelated command with the same number.
    private readonly ConditionalWeakTable<ShellConfirmation, string> approvals = new();

    private sealed record Prompt(string Id, string TurnId, ShellConfirmation? Shell, UserQuestionSet? Set)
    {
        public object Describe()
        {
            if (Shell is { } command)
                return new { Id, TurnId, command.ApprovalTool,
                    approval = command.ApprovalTool?.Name is "file_write" or "file_edit" or "file_multi_edit"
                        ? "fileChange" : "commandExecution",
                    questions = new[] { new { id = "decision", header = command.Server, question = command.Summary } } };
            return new { Id, TurnId, async = !Set!.Blocking, questions = Set.Questions.Select((item, i) => new
            {
                id = $"q{i}", item.Question, item.AllowMultiple, options = item.Options.Select(label => new { label })
            }) };
        }
    }

    private Prompt? PendingPrompt(string id, string? turn)
    {
        if (turn != null && runtime.ShellConfirmation.Pending is { } shell && shell.ConversationId == id)
            return new(approvals.GetValue(shell, _ => Guid.NewGuid().ToString("N")), turn, shell, null);
        var set = runtime.Questions.Requests.Where(r => r.ConversationId == id && !r.Delivering &&
            (!r.Blocking || turn != null)).OrderByDescending(r => r.Blocking).FirstOrDefault();
        return set == null ? null : new(set.Id, set.Blocking ? turn! : "ask-" + set.Id, null, set);
    }

    private async Task<object> AnswerAsync(DurableGraphSnapshot graph, JsonElement command)
    {
        var prompt = PendingPrompt(graph.Conversation.Id, graph.Runs.LastOrDefault(r => r.IsLive)?.Id);
        if (prompt == null || prompt.Id != Text(command, "requestId") || prompt.TurnId != Text(command, "turnId"))
            throw new InvalidOperationException();
        var answers = command.GetProperty("answers");
        if (answers.ValueKind != JsonValueKind.Object ||
            answers.EnumerateObject().Count() != (prompt.Set?.Questions.Count ?? 1)) throw new InvalidOperationException();
        if (prompt.Shell is { } shell)
        {
            var decisions = answers.GetProperty("decision");
            if (decisions.GetArrayLength() != 1 || decisions[0].GetString() is not ("allow-once" or "deny") ||
                !runtime.ShellConfirmation.Resolve(shell.Id, decisions[0].GetString() == "allow-once", trustServer: false))
                throw new InvalidOperationException();
        }
        else
        {
            var set = prompt.Set!;
            var parsed = set.Questions.Select((item, i) =>
            {
                var values = answers.GetProperty($"q{i}").EnumerateArray().Select(e => e.GetString()!).ToArray();
                if (values.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException();
                var choices = values.Where(v => item.Options.Contains(v)).ToArray();
                var text = values.Where(v => !item.Options.Contains(v)).SingleOrDefault();
                return new UserAnswer(choices, text, values.Length > 0);
            }).ToArray();
            if (!await runtime.Questions.SubmitAsync(set.Id, parsed)) throw new InvalidOperationException();
        }
        return new { accepted = true };
    }

    internal sealed record Actions(string MessageId, string Revision, bool Regenerate, bool Fork, bool Edit,
        bool Delete, int BranchIndex, int BranchCount, bool ForkConversation);

    // Agent chats have their own graph and mailbox, just like the selected parent chat.
    private static string? ActionVersion(DurableGraphSnapshot graph) =>
        graph.Runs.Any(run => run.IsLive) ? null : ChatPath.GraphRevision(graph);

    private static Actions? Describe(ChatPath path, StoredMessage row, string? version, bool configured)
    {
        if (row.Role is not (StoredMessageRole.Model or StoredMessageRole.User)) return null;
        string Revision() => Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(version + "/" + row.Id + "/" + row.Payload.Json)));
        // A summary is a standalone output, never a branch anchor. Regeneration
        // replaces it at the same ID and deletion must preserve its descendants.
        if (row.Id.StartsWith("compact_", StringComparison.Ordinal))
            return version != null && row.Role == StoredMessageRole.Model &&
                row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error
                ? new(row.Id, Revision(), configured, false, false, true, 0, 1, false) : null;
        var anchor = path.ActionAnchor(row);
        if (anchor == null) return null;
        var branches = path.Siblings(anchor);
        int index = branches.ToList().FindIndex(item => item.Id == anchor.Id);
        if (index < 0) return null;
        // A live path can display its sibling position but grants no mutation.
        // Both old and new clients reject an empty revision for dispatch.
        if (version == null) return branches.Count > 1
            ? new(row.Id, "", false, false, false, false, index, branches.Count, false) : null;
        var user = row.Role == StoredMessageRole.User;
        bool canDelete = anchor.ParentId != null || !ChatPath.BranchDeletesConversation(path.Graph, anchor.Id);
        return new(row.Id, Revision(), !user && configured, !user, user && configured, canDelete, index, branches.Count, path.Visible[^1].Id == row.Id);
    }

    private async Task<object> MessageActionAsync(DurableGraphSnapshot graph, JsonElement command, CancellationToken token,
        Action checkOwner)
    {
        var id = graph.Conversation.Id;
        var version = ActionVersion(graph) ?? throw new InvalidOperationException();
        var path = new ChatPath(graph);
        var target = path.Visible.Single(row => row.Id == Text(command, "messageId"));
        var action = Text(command, "action");
        var config = action is "edit" or "regenerate"
            ? runtime.ReadChatModels(graph.Conversation.ModelId, true).Configuration : null;
        checkOwner();
        var grant = Describe(path, target, version, config != null);
        if (grant == null || grant.Revision != Text(command, "revision")) throw new InvalidOperationException();
        if (target.Id.StartsWith("compact_", StringComparison.Ordinal))
        {
            var marker = new RemoteCompactTarget(target, version, checkOwner);
            if (action == "regenerate" && grant.Regenerate)
            {
                var replacement = await runtime.Compaction.RecompactRemoteAsync(marker, config!, token);
                var admitted = await ExecutionRun.RequireAdmissionAsync(replacement);
                return new { accepted = true, turnId = admitted.Identity.RunId };
            }
            if (action == "delete" && grant.Delete && await runtime.Compaction.DeleteRemoteAsync(marker, token))
                return new { accepted = true };
            throw new InvalidOperationException();
        }
        var anchor = path.ActionAnchor(target) ?? throw new InvalidOperationException();
        switch (action)
        {
            case "fork" when grant.Fork:
            case "forkConversation" when grant.ForkConversation:
                // The top menu clones the entire selected path, including final protocol rows.
                var fork = await runtime.Branches.ForkAsync(id, action == "fork" ? target.Id : null, token, version);
                return new { accepted = true, sessionId = fork.Id };
            case "edit" when grant.Edit:
            case "regenerate" when grant.Regenerate:
                token.ThrowIfCancellationRequested();
                var run = action == "edit"
                    ? await runtime.Branches.EditAsync(id, target, Text(command, "text")!, config!, CancellationToken.None, version)
                    : await runtime.Branches.RegenerateAsync(id, target, config!, CancellationToken.None, version);
                var accepted = await ExecutionRun.RequireAdmissionAsync(run);
                return new { accepted = true, turnId = accepted.Identity.RunId };
            case "delete" when grant.Delete:
                if (await runtime.Branches.DeleteAsync(id, anchor, graph.MessageSelections, token, version))
                    return new { accepted = true };
                break;
            case "next":
            case "previous":
                var index = grant.BranchIndex + (action == "next" ? 1 : -1);
                if (index < 0 || index >= grant.BranchCount) break;
                var sibling = path.Siblings(anchor)[index];
                if (await runtime.Branches.SelectAsync(id, anchor, sibling.Id, graph.MessageSelections, token, version))
                    return new { accepted = true, targetMessageId = sibling.Id };
                break;
        }
        throw new InvalidOperationException();
    }

    private async Task<object> RemoveQueuedAsync(string id, JsonElement command, CancellationToken token, Action checkOwner)
    {
        checkOwner();
        var queueId = Text(command, "queueId");
        // Dispatch has already read op and id. Require exactly these three
        // distinct properties so duplicates and upload handles cannot ride along.
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParseExact(queueId, "N", out _) ||
            command.EnumerateObject().Count() != 3) throw new InvalidDataException();
        if (ReadChatHeader(id) == null) throw new InvalidOperationException();

        var conversation = runtime.Host.OpenConversation(id);
        checkOwner();
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, runtime.RemoteServices.Stopping);
        if (!await conversation.RemoveManualQueuedAsync(queueId, admission.Token)) throw new InvalidOperationException();
        return new { accepted = true };
    }

    private readonly FiloContextSamples usage = new();

    private Task<ContextUsage?> EstimateAsync(ChatPath path, OpenAiChatConfiguration? config,
        bool generating, CancellationToken token, long request)
    {
        var graph = path.Graph;
        var id = graph.Conversation.Id;
        var scope = config == null ? null : FiloContextScope.Capture(path, config, generating, runtime.Settings.Read());
        return usage.ReadAsync(id, request, scope, () => runtime.EstimateContextAsync(id, config!, token, graph), token);
    }

    private object[] Statuses(IEnumerable<RemoteSessionHead> sessions, CancellationToken token)
    {
        var running = runtime.ReadGeneratingConversations();
        return sessions.Select(session =>
        {
            token.ThrowIfCancellationRequested();
            var (chat, active, completed) = session;
            var prompt = PendingPrompt(chat.Id, active);
            return (object)new
            {
                chat.Id, status = active != null || running.Contains(chat.Id) ? "active" : "idle",
                activeTurnId = active, completedTurnId = completed, silentCompletion = session.SilentCompletion,
                hasUnreadTurn = chat.HasUnreadGeneration,
                requestId = prompt?.Id, approval = prompt?.Shell != null
            };
        }).ToArray();
    }

    // Deferred requests may belong to older conversations or an agent outside the first
    // catalog page. Enumerate in-memory owners first. Idle monitoring does no database work.
    private object[] PendingInteractions(CancellationToken token)
    {
        var owners = runtime.Questions.Requests.Where(r => !r.Delivering)
            .Select(r => r.ConversationId).ToHashSet(StringComparer.Ordinal);
        if (runtime.ShellConfirmation.Pending is { } shell) owners.Add(shell.ConversationId);
        if (owners.Count == 0) return [];
        var result = new List<object>();
        foreach (var (chat, active, _) in runtime.ReadRemoteSessions(token, ids: owners))
        {
            token.ThrowIfCancellationRequested();
            if (PendingPrompt(chat.Id, active) is { } prompt)
                result.Add(new { chat.Id, requestId = prompt.Id, approval = prompt.Shell != null });
        }
        return result.ToArray();
    }

    private object QueryStatuses(JsonElement command, CancellationToken token)
    {
        var ids = command.GetProperty("ids").EnumerateArray().Select(i => i.GetString()).ToArray();
        if (ids.Length is < 1 or > 12 || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException();
        var rows = runtime.ReadRemoteSessions(token, ids: ids.Select(id => id!).ToHashSet(StringComparer.Ordinal));
        return new { statuses = Statuses(rows, token) };
    }

    private object[] Agents(string id) =>
        runtime.Store.ReadAgents(id).Take(256).Select(c => (object)new
        {
            c.Id, name = c.Title.Length <= 192 ? c.Title : c.Title[..(char.IsHighSurrogate(c.Title[191]) ? 191 : 192)]
        }).ToArray();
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
