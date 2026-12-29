using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Agora.Storage;

namespace Agora.Execution;

// One actor per socket. Commands, visible row subscriptions, and store invalidations
// are serialized so a late projection never overwrites a newer Open.
internal sealed partial class WebBrowserSession(DesktopRuntime runtime, WebSocket socket, string session)
{
    private readonly Channel<Inbox> commands = Channel.CreateBounded<Inbox>(new BoundedChannelOptions(64)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private readonly string draftPrefix = "web-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session))) + "-";
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal bool OwnedBy(string key) => key == session;
    private string? conversationId;
    private string newId = Guid.NewGuid().ToString("N");
    private string? newModel;
    private string? displayedPair;

    private object? BrowserSyncChoice(ComposerDraft draft)
    {
        var policy = runtime.Store.NewChatSync;
        displayedPair = conversationId == null ? policy.DraftKey : null;
        if (conversationId != null) return null;
        var choice = policy.Choice(draft);
        if (choice.Length == 0 && policy.Pair == null) return null;
        return new { enabled = choice.Length != 0, available = policy.Enabled, device = policy.Device ?? "",
            review = !policy.Allows(choice) };
    }

    private string BrowserRecipient(JsonElement command, string field)
    {
        var policy = runtime.Store.NewChatSync;
        if (displayedPair == null || policy.DraftKey != displayedPair || policy.Device != Text(command, field))
            throw new SyncScopeChangedException();
        return displayedPair;
    }

    private void SyncPolicyChanged() => Invalidate(Invalidation.Draft);
    private long seq = -1, actionId, editRevision, acceptedVersion;
    // Android WebUiSync.DRAWER_PAGE_SIZE: the drawer asks for the next page when the browser reports
    // the limit it is showing.
    private const int DrawerPageSize = 80;
    private int dirty, listLimit = DrawerPageSize;
    private BrowserMessageFeed feed = new();
    private string Target => conversationId ?? newId;
    private string Owner => draftPrefix + (conversationId ?? "draft");
    private CancellationToken token;
    private static JsonElement Value(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement data, string key) =>
        Value(data, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    private static long Number(JsonElement data, string key) =>
        Value(data, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) ? number : 0;
    private static bool Flag(JsonElement data, string key) => Value(data, key).GetBoolean();
    private async Task EmitAsync(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
    }

    [Flags]
    private enum Invalidation { Catalog = 1, Chat = 2, Draft = 4, Interactions = 8, Appearance = 16, Delivery = 32, Queue = 64 }

    private void Changed(string id)
    {
        var target = Volatile.Read(ref current);
        bool active = id.Length == 0 || target?.Chat == id || Volatile.Read(ref activeChildren).Contains(id);
        Invalidate(Invalidation.Catalog | (active ? Invalidation.Chat : 0));
    }

    private void AppearanceChanged() => Invalidate(Invalidation.Appearance | Invalidation.Chat);
    private void DeliveryChanged() => Invalidate(Invalidation.Delivery);

    private void DraftChanged(string owner)
    {
        if (Volatile.Read(ref current)?.Owner == owner) Invalidate(Invalidation.Draft);
    }

    private void Invalidate(Invalidation scope)
    {
        if (Interlocked.Or(ref dirty, (int)scope) == 0) _ = EnqueueRefreshAsync();
    }

    private async Task EnqueueRefreshAsync()
    {
        try
        {
            // Coalesce checkpoint bursts without blocking the command reader or losing
            // the invalidation when the socket mailbox is full.
            await Task.Delay(35, token);
            await commands.Writer.WriteAsync(default, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }

    private async Task RefreshInvalidatedAsync()
    {
        var scope = (Invalidation)Interlocked.Exchange(ref dirty, 0);
        if (scope.HasFlag(Invalidation.Catalog) || scope.HasFlag(Invalidation.Delivery) && DeliveryNeedsRefresh())
            await CatalogAsync();
        if (scope.HasFlag(Invalidation.Appearance))
        {
            feed.InvalidateAppearance();
            await DisplayAsync();
        }
        if (seq < 0) return;
        if (scope.HasFlag(Invalidation.Chat)) { await RefreshAsync(); return; }
        bool queueChanged = scope.HasFlag(Invalidation.Queue) && await RefreshQueueAsync();
        if ((queueChanged || scope.HasFlag(Invalidation.Draft)) && emitComposer != null)
            await emitComposer(runtime.ReadComposerDraft(Owner));
        if (scope.HasFlag(Invalidation.Interactions)) await InteractionsAsync();
    }

    internal async Task ServeAsync(CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        token = linked.Token;
        using var retire = token.Register(() => Volatile.Read(ref current)?.Retire());
        var receive = ReceiveAsync(linked);
        var searches = Task.WhenAll(RunSearchAsync(localSearch), RunSearchAsync(globalSearch));
        runtime.Store.Changed += Changed;
        runtime.Store.NewChatPolicyChanged += SyncPolicyChanged;
        runtime.ComposerDraftChanged += DraftChanged;
        runtime.AppearanceChanged += AppearanceChanged;
        runtime.BrowserSyncChanged += DeliveryChanged;
        runtime.AgentActivityChanged += Changed;
        runtime.Questions.Changed += InteractionChanged;
        runtime.ShellConfirmation.Changed += InteractionChanged;
        try
        {
            await EmitAsync(new { type = "connection", connectionId = Id });
            await DisplayAsync();
            await CatalogAsync();
            await foreach (var envelope in commands.Reader.ReadAllAsync(token))
            {
                // ReadAllAsync may still yield buffered commands after cancellation.
                token.ThrowIfCancellationRequested();
                if (runtime.RemoteServices.IsClosing) break;
                if (envelope.Result is { } result) { await PublishSearchAsync(result); continue; }
                var command = envelope.Command;
                if (command.ValueKind == JsonValueKind.Undefined)
                {
                    await RefreshInvalidatedAsync();
                    continue;
                }
                if (command.ValueKind != JsonValueKind.Object || Text(command, "connectionId") is { } key && key != Id) continue;
                try { await DispatchAsync(command); }
                catch (Exception e) when (e is not (WebSocketException or OperationCanceledException))
                {
                    await EmitAsync(new { type = "snackbar", message = e is CompactCapacityException or SyncScopeChangedException ? e.Message : "Could not complete this action." });
                    await SettleAsync(command, false);
                    if (seq >= 0) await RefreshAsync();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            PublishTarget(null);
            runtime.Store.Changed -= Changed;
            runtime.Store.NewChatPolicyChanged -= SyncPolicyChanged;
            runtime.ComposerDraftChanged -= DraftChanged;
            runtime.AppearanceChanged -= AppearanceChanged;
            runtime.BrowserSyncChanged -= DeliveryChanged;
            runtime.AgentActivityChanged -= Changed;
            runtime.Questions.Changed -= InteractionChanged;
            runtime.ShellConfirmation.Changed -= InteractionChanged;
            linked.Cancel();
            await searches;
            globalSearch.Reset();
            localSearch.Reset();
            try { await receive; } catch (OperationCanceledException) { }
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
    }

    private async Task ReceiveAsync(CancellationTokenSource connection)
    {
        var buffer = new byte[128 * 1024];
        try
        {
            while (!token.IsCancellationRequested)
            {
                int offset = 0;
                while (true)
                {
                    if (offset == buffer.Length) return;
                    var result = await socket.ReceiveAsync(buffer.AsMemory(offset), token);
                    if (result.MessageType != WebSocketMessageType.Text) return;
                    offset += result.Count;
                    if (result.EndOfMessage) break;
                }
                using var json = JsonDocument.Parse(buffer.AsMemory(0, offset), new JsonDocumentOptions { MaxDepth = 24 });
                await commands.Writer.WriteAsync(new(json.RootElement.Clone()), token);
            }
        }
        catch (JsonException) { }
        catch (WebSocketException) { }
        finally
        {
            // A remote close must also release a blocked socket write and uploads
            // issued over other HTTP requests. Admitted turns outlive the socket.
            await connection.CancelAsync();
            commands.Writer.TryComplete();
        }
    }

    private async Task OpenAsync(string? id)
    {
        PublishTarget(null);
        var owner = draftPrefix + (id ?? "draft");
        long epoch = runtime.Store.CaptureDraftEpoch(owner);
        if (id != null && runtime.Store.ReadChatHeader(id) is null)
        {
            await EmitAsync(new { type = "deleted", conversationId = id, seq });
            id = null;
            owner = draftPrefix + "draft";
            epoch = runtime.Store.CaptureDraftEpoch(owner);
        }
        emitComposer = null;
        localSearch.Reset();
        conversationId = id;
        feed = new BrowserMessageFeed();
        deleteOffer = null;
        displayedRun = null;
        editRevision = 0;
        PublishTarget(new BrowserDraftTarget(seq, owner, epoch, id));
        runtime.OpenComposerDraft(Owner);
        await EmitAsync(new { type = "opened", conversationId, seq });
        await RefreshAsync();
    }

    private async Task DispatchAsync(JsonElement command)
    {
        string? type = Text(command, "type");
        string? id = Text(command, "conversationId");
        long request = Number(command, "seq");
        string text = Text(command, "text") ?? "";
        switch (type)
        {
            case "open":
                if (request > seq) { seq = request; await OpenAsync(id); }
                return;
            case "list_more":
                if (Number(command, "tokens") == listLimit) listLimit += DrawerPageSize;
                await CatalogAsync();
                return;
            case "search": await StartSearchAsync(globalSearch, command, null); return;
            case "conversation_delete_preview": case "conversation_delete":
                await ConversationDeleteAsync(command);
                return;
            case "pin": case "conversation_title": case "conversation_rename":
                var chat = id is null ? null : runtime.Store.ReadChatHeader(id);
                if (chat is null) { await SettleAsync(command, false); return; }
                switch (type)
                {
                    case "pin": await runtime.ToggleChatPinAsync(chat.Id, !Flag(command, "enabled")); break;
                    case "conversation_title": await runtime.GenerateChatTitleAsync(chat.Id, token); break;
                    case "conversation_rename": await runtime.RenameChatAsync(chat, text, token); break;
                }
                await CatalogAsync();
                return;
            case "watch":
                // The bundled client sends an unscoped watch after Open. Also
                // honor explicit scope from newer clients without dropping the
                // current watch set on a late or malformed subscription.
                if (seq < 0 || Value(command, "seq").ValueKind != JsonValueKind.Undefined && request != seq ||
                    Value(command, "conversationId").ValueKind != JsonValueKind.Undefined && id != conversationId) return;
                feed.Watch(Value(command, "messageIds"));
                if (conversationId != null && runtime.Store.ReadSnapshot(conversationId) is { } graph)
                    await BodiesAsync(new BrowserMessagePath(graph));
                return;
        }
        if (seq < 0 || request != seq || id != null && id != conversationId) return;
        // Old clients sent only seq. An explicit target, including null, must match the
        // displayed chat and generation before the command can advance the action counter.
        if (type == "stop" && (displayedRun == null ||
            Value(command, "conversationId").ValueKind != JsonValueKind.Undefined && id != conversationId ||
            Value(command, "requestId").ValueKind != JsonValueKind.Undefined && Text(command, "requestId") != displayedRun))
            return;
        if (Number(command, "actionId") is > 0 and var action)
        {
            if (action <= actionId) return;
            actionId = action;
        }
        if (type == "conversation_search")
        {
            if (conversationId != null) await StartSearchAsync(localSearch, command, conversationId);
            return;
        }
        string Scope() => conversationId == null && Value(command, "syncEnabled").ValueKind == JsonValueKind.True
            ? BrowserRecipient(command, "syncDevice") : "";
        if (type == "draft")
        {
            if (Number(command, "revision") <= editRevision) return;
            if (current == null || runtime.TryWriteComposerText(Owner, text, current.Epoch, Scope(), token) == null)
            {
                await EmitAsync(new { type = "deleted", conversationId, seq });
                await OpenAsync(null);
                return;
            }
            editRevision = Number(command, "revision");
            return;
        }
        // A stop already carries the identity from the last successful composer
        // projection. The mailbox checks it again without waiting on a graph read.
        if (type == "stop" && displayedRun is { } expected)
        {
            await runtime.Host.OpenConversation(Target).StopExpectedAsync(expected, token);
            await RefreshAsync();
            return;
        }
        bool needsGraph = type is "edit" or "regenerate" or "branch" or "delete" or "fork" or "recompact";
        var snapshot = conversationId != null && needsGraph ? runtime.Store.ReadSnapshot(conversationId) : null;
        var header = conversationId == null || needsGraph ? snapshot?.Conversation : runtime.Store.ReadChatHeader(conversationId);
        if (conversationId != null && header == null) { await OpenAsync(null); return; }
        ChatModelState? models = null;
        ChatModelState Models() => models ??= runtime.ReadChatModels(header?.ModelId ?? newModel, true);
        OpenAiChatConfiguration Config() => Models().Configuration ?? throw new InvalidOperationException();
        BrowserMessagePath? settled = null;
        switch (type)
        {
            case "new_chat_sync":
                if (conversationId != null || current == null ||
                    Value(command, "enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException();
                runtime.ChooseNewChatSync(Owner, Flag(command, "enabled")
                    ? BrowserRecipient(command, "device") : "", current.Epoch, token);
                break;
            case "send":
                var config = Config();
                if (current == null || runtime.TryWriteComposerText(Owner, text, current.Epoch, Scope(), token) == null)
                    throw new InvalidOperationException();
                var frozen = runtime.FreezeComposerInput(Owner);
                if (conversationId == null && (frozen.SyncPair ?? "") != Scope())
                    throw new SyncScopeChangedException();
                if (frozen.Epoch != current.Epoch || frozen.Text != text || !current.Matches(frozen.Attachments) ||
                    frozen.Attachments.Any(item => item.State is "failed" or "selecting"))
                    throw new InvalidOperationException();
                var receipt = await runtime.SendComposerInputAsync(frozen, Target, config, token);
                if (receipt.Run == null && !receipt.Queued) throw new InvalidOperationException();
                if (receipt.Run != null) _ = receipt.Run.ObserveCompletionAsync();
                acceptedVersion++;
                if (conversationId == null)
                {
                    var sent = newId;
                    newId = Guid.NewGuid().ToString("N");
                    var revision = editRevision;
                    await OpenAsync(sent);
                    editRevision = revision;
                }
                break;
            case "model":
                var model = Models().Choices.Single(entry => entry.Reference.Prefixed == Text(command, "modelId"));
                if (header == null) newModel = model.Reference.Prefixed;
                else await runtime.SelectConversationModelAsync(header, model.Reference);
                break;
            case "remove_queued": await runtime.Host.OpenConversation(Target).RemoveQueuedAsync(Text(command, "queuedId")!); break;
            case "send_queued": await runtime.Host.OpenConversation(Target).RetryGuidanceAsync(); break;
            case "session_tools": case "session_tool_toggle":
                await SessionToolsAsync(command, Config()); break;
            case "setting":
                if (Models().Selected?.Reference.Prefixed != Text(command, "modelId")) throw new InvalidOperationException();
                var setting = Text(command, "setting")!;
                var controls = Config().ControlsFor(runtime.ReadChatThinking(Target));
                bool supported = setting switch
                {
                    "thinkingLevel" => controls.Efforts.Contains(Text(command, "value")),
                    "thinkingEnabled" => controls.Thinking && (controls.CanDisable || Flag(command, "enabled")),
                    "thinkingBudgetTokens" => controls.Budget,
                    "thinkingBudgetEnabled" => controls.Budget && !controls.RequiredBudget,
                    "openAiServiceTier" or "openAiServiceTierEnabled" => controls.ServiceTier,
                    "openAiWebSearchEnabled" => Config().ResponsesApi || Config().SupportsDeepSeekSearch &&
                        Config().DisplayThinking(runtime.ReadChatThinking(Target)).Enabled,
                    "googleSearchEnabled" or "codeExecutionEnabled" => Config().Protocol == Agora.Providers.ProviderProtocol.Gemini,
                    _ => true
                };
                if (!supported)
                {
                    await EmitAsync(new { type = "snackbar", message = "This setting is unavailable for the selected model." });
                    break;
                }
                if (setting is "thinkingLevel" or "openAiServiceTier" or "thinkingBudgetTokens")
                    await runtime.SetChatLevelAsync(Target, setting, Text(command, "value") ?? Number(command, "tokens").ToString());
                else await runtime.SetChatSwitchAsync(Target, setting, Flag(command, "enabled"));
                break;
            case "share":
                await SettleAsync(command, true, runtime.ShareConversation(Target, Text(command, "messageId")));
                break;
            case "edit": case "regenerate": case "branch": case "delete": case "fork":
                if (snapshot == null) throw new InvalidOperationException();
                settled = await RowAsync(command, snapshot, type is "edit" or "regenerate" ? Config() : null);
                break;
            case "attachment_retry": case "attachment_remove": case "attachment_pdf": case "attachment_video":
                await ChangeAttachmentAsync(command); break;
            default:
                await ExtraAsync(command, type is "compact" or "recompact" ? Config() : null, snapshot);
                break;
        }
        await RefreshAsync(settled);
    }

    private async Task<BrowserMessagePath?> RowAsync(JsonElement command, DurableGraphSnapshot graph, OpenAiChatConfiguration? config)
    {
        var type = Text(command, "type");
        var rows = DesktopRuntime.SelectedMessages(graph);
        var target = rows.SingleOrDefault(row => row.Id == Text(command, "messageId"));
        if (type == "fork")
        {
            if (target == null && Text(command, "messageId") != null) throw new InvalidOperationException();
            var chat = await runtime.Branches.ForkAsync(Target, target?.Id, token);
            await SettleAsync(command, true);
            await OpenAsync(chat.Id);
            return null;
        }
        if (target == null) throw new InvalidOperationException();
        if (type is "edit" or "regenerate")
        {
            var run = type == "edit"
                ? await runtime.Branches.EditAsync(Target, target, Text(command, "text")!, config!, token)
                : await runtime.Branches.RegenerateAsync(Target, target, config!, token);
            await ExecutionRun.RequireAdmissionAsync(run, token);
            return null;
        }
        if (type == "delete" && target.Id.StartsWith("compact_", StringComparison.Ordinal))
        {
            if (!feed.MatchesCompact(target)) return await SettleAsync(command, false);
            return await SettleAsync(command, await runtime.DeleteCompactAsync(Target, target.Id, token, target));
        }
        var anchor = ChatPath.MessageActionAnchor(graph, target) ?? throw new InvalidOperationException();
        bool success;
        if (type == "delete")
        {
            var confirmation = await AuthorizeBranchDeleteAsync(command, target.Id);
            success = confirmation != null &&
                await runtime.Branches.DeleteAsync(Target, anchor, confirmation.Displayed.MessageSelections, token,
                    confirmation: confirmation);
        }
        else
        {
            var branches = ChatPath.MessageBranches(graph, anchor);
            int index = checked((int)Number(command, "branchIndex"));
            int direction = checked((int)Number(command, "direction"));
            success = Text(command, "branchAnchorMessageId") == anchor.Id && Text(command, "branchAnchorParentId") == anchor.ParentId &&
                Number(command, "totalBranches") == branches.Count && direction is 1 or -1 &&
                index >= 0 && index < branches.Count && branches[index].Id == anchor.Id &&
                index + direction >= 0 && index + direction < branches.Count &&
                await runtime.Branches.SelectAsync(Target, anchor, branches[index + direction].Id, graph.MessageSelections, token);
        }
        return await SettleAsync(command, success);
    }

    private async Task<BrowserMessagePath?> SettleAsync(JsonElement command, bool success, string? text = null)
    {
        var request = Number(command, "actionId");
        var action = Text(command, "type");
        switch (action)
        {
            case "branch": case "delete":
                var graph = runtime.Store.ReadSnapshot(Target);
                var page = graph == null ? null : new BrowserMessagePath(graph);
                await EmitAsync(new { type = "row_action", conversationId, seq, actionId = request, success,
                    path = page?.Entries() ?? [] });
                return page;
            case "fork": case "share":
                await EmitAsync(new { type = "page_action", action, conversationId, seq, actionId = request, success, text }); break;
            case "conversation_delete":
                await EmitAsync(new { type = action, conversationId = Text(command, "conversationId"), actionId = request, success });
                break;
        }
        return null;
    }
}
