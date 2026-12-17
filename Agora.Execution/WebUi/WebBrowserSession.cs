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
    private readonly Channel<JsonElement> commands = Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(64)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private readonly string draftPrefix = "web-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session))) + "-";
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal bool OwnedBy(string key) => key == session;
    private string? conversationId;
    private string newId = Guid.NewGuid().ToString("N");
    private string? newModel;
    private long seq = -1, actionId, editRevision, acceptedVersion;
    private int dirty, listLimit = 50;
    private readonly HashSet<string> watched = [];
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

    private void Changed(string _)
    {
        if (Interlocked.Exchange(ref dirty, 1) == 0 && !commands.Writer.TryWrite(default)) Interlocked.Exchange(ref dirty, 0);
    }

    internal async Task ServeAsync(CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        token = linked.Token;
        var receive = ReceiveAsync();
        runtime.Store.Changed += Changed;
        runtime.ComposerDraftChanged += Changed;
        runtime.AgentActivityChanged += Changed;
        runtime.Questions.Changed += InteractionChanged;
        runtime.ShellConfirmation.Changed += InteractionChanged;
        try
        {
            await EmitAsync(new { type = "connection", connectionId = Id });
            await DisplayAsync();
            await CatalogAsync();
            await foreach (var command in commands.Reader.ReadAllAsync(token))
            {
                if (command.ValueKind == JsonValueKind.Undefined)
                {
                    await Task.Delay(35, token);
                    Interlocked.Exchange(ref dirty, 0);
                    await CatalogAsync();
                    if (seq >= 0) await RefreshAsync();
                    continue;
                }
                if (command.ValueKind != JsonValueKind.Object || Text(command, "connectionId") is { } key && key != Id) continue;
                try { await DispatchAsync(command); }
                catch (Exception e) when (e is not (WebSocketException or OperationCanceledException))
                {
                    await EmitAsync(new { type = "snackbar", message = "Could not complete this action." });
                    await SettleAsync(command, false);
                    if (seq >= 0) await RefreshAsync();
                }
            }
        }
        finally
        {
            runtime.Store.Changed -= Changed;
            runtime.ComposerDraftChanged -= Changed;
            runtime.AgentActivityChanged -= Changed;
            runtime.Questions.Changed -= InteractionChanged;
            runtime.ShellConfirmation.Changed -= InteractionChanged;
            linked.Cancel();
            try { await receive; } catch (OperationCanceledException) { }
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
    }

    private async Task ReceiveAsync()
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
                await commands.Writer.WriteAsync(json.RootElement.Clone(), token);
            }
        }
        catch (JsonException) { }
        catch (WebSocketException) { }
        finally { commands.Writer.TryComplete(); }
    }

    private async Task OpenAsync(string? id)
    {
        if (id != null && runtime.Store.ReadSnapshot(id) is null)
        {
            await EmitAsync(new { type = "deleted", conversationId = id, seq });
            id = null;
        }
        conversationId = id;
        watched.Clear();
        lastPayloads.Clear();
        lastStream = null;
        editRevision = 0;
        Volatile.Write(ref current, new TargetSnapshot(seq, Owner));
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
                listLimit = Math.Min(100000, listLimit + 50);
                await CatalogAsync();
                return;
            case "search": await SearchAsync(command); return;
            case "pin": case "conversation_title": case "conversation_rename": case "conversation_delete":
                var chat = id is null ? null : runtime.Store.ReadSnapshot(id)?.Conversation;
                if (chat is null) { await SettleAsync(command, false); return; }
                switch (type)
                {
                    case "pin": await runtime.ToggleChatPinAsync(chat.Id, !Flag(command, "enabled")); break;
                    case "conversation_title": await runtime.GenerateChatTitleAsync(chat.Id, token); break;
                    case "conversation_rename": await runtime.RenameChatAsync(chat, text, token); break;
                    case "conversation_delete":
                        await runtime.DeleteConversationTreeAsync(chat);
                        await SettleAsync(command, true);
                        break;
                }
                await CatalogAsync();
                return;
            case "watch":
                watched.Clear();
                foreach (var item in Value(command, "messageIds").EnumerateArray().Take(200))
                    if (item.GetString() is { } message) watched.Add(message);
                if (conversationId != null && runtime.Store.ReadSnapshot(conversationId) is { } graph)
                    await BodiesAsync(graph);
                return;
        }
        if (seq < 0 || request != seq || id != null && id != conversationId) return;
        if (Number(command, "actionId") is > 0 and var action)
        {
            if (action <= actionId) return;
            actionId = action;
        }
        var snapshot = conversationId == null ? null : runtime.Store.ReadSnapshot(conversationId);
        if (conversationId != null && snapshot == null) { await OpenAsync(null); return; }
        if (type == "draft")
        {
            if (Number(command, "revision") <= editRevision) return;
            editRevision = Number(command, "revision");
            runtime.WriteComposerText(Owner, text);
            return;
        }
        var models = runtime.ReadChatModels(snapshot?.Conversation.ModelId ?? newModel, true);
        OpenAiChatConfiguration Config() => models.Configuration ?? throw new InvalidOperationException();
        switch (type)
        {
            case "send":
                var config = Config();
                runtime.WriteComposerText(Owner, text);
                var frozen = runtime.FreezeComposerInput(Owner);
                if (frozen.Text != text || frozen.Attachments.Any(item => item.State is "failed" or "selecting"))
                    throw new InvalidOperationException();
                var receipt = await runtime.SendComposerInputAsync(frozen, Target, config, token);
                if (receipt.Run == null && !receipt.Queued) throw new InvalidOperationException();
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
                var model = models.Choices.Single(entry => entry.Reference.Prefixed == Text(command, "modelId"));
                if (snapshot == null) newModel = model.Reference.Prefixed;
                else await runtime.SelectConversationModelAsync(snapshot.Conversation, model.Reference);
                break;
            case "stop": await runtime.Host.OpenConversation(Target).StopAsync(token); break;
            case "remove_queued": await runtime.Host.OpenConversation(Target).RemoveQueuedAsync(Text(command, "queuedId")!); break;
            case "send_queued": await runtime.Host.OpenConversation(Target).RetryGuidanceAsync(); break;
            case "session_tools": case "session_tool_toggle":
                await SessionToolsAsync(command, Config()); break;
            case "setting":
                if (models.Selected?.Reference.Prefixed != Text(command, "modelId")) throw new InvalidOperationException();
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
            case "conversation_search": await SearchAsync(command); return;
            case "edit": case "regenerate": case "branch": case "delete": case "fork": case "share":
                await RowAsync(command, snapshot!, models); break;
            case "attachment_retry": case "attachment_remove": case "attachment_pdf": case "attachment_video":
                await ChangeAttachmentAsync(command); break;
            default: await ExtraAsync(command, models); break;
        }
        await RefreshAsync();
    }

    private async Task RowAsync(JsonElement command, DurableGraphSnapshot graph, ChatModelState models)
    {
        var type = Text(command, "type");
        var rows = DesktopRuntime.SelectedMessages(graph);
        var target = rows.SingleOrDefault(row => row.Id == Text(command, "messageId"));
        if (type == "share")
        {
            string transcript = string.Join("\n\n", rows.Where(IsVisible).Select(row => row.Role + "\n" +
                (row.Role == StoredMessageRole.User ? Text(row.Payload.Element, "text") : AnswerCitations.Copy(row.Payload.Element))));
            await SettleAsync(command, true, transcript);
            return;
        }
        if (type == "fork")
        {
            if (target == null && Text(command, "messageId") != null) throw new InvalidOperationException();
            var chat = await runtime.ForkConversationAsync(Target, target?.Id, token);
            await SettleAsync(command, true);
            await OpenAsync(chat.Id);
            return;
        }
        if (target == null) throw new InvalidOperationException();
        if (type == "edit") { await runtime.EditMessageAsync(Target, target, Text(command, "text")!, models.Configuration!, token); return; }
        if (type == "regenerate") { await runtime.RegenerateAsync(Target, target, models.Configuration!, token); return; }
        if (type == "delete" && target.Id.StartsWith("compact_", StringComparison.Ordinal))
        {
            await SettleAsync(command, await runtime.DeleteCompactAsync(Target, target.Id, token));
            return;
        }
        var anchor = DesktopRuntime.MessageActionAnchor(graph, target) ?? throw new InvalidOperationException();
        bool success;
        if (type == "delete")
            success = await runtime.DeleteBranchAsync(Target, anchor, graph.MessageSelections, token);
        else
        {
            var branches = DesktopRuntime.MessageBranches(graph, anchor);
            int index = checked((int)Number(command, "branchIndex"));
            int direction = checked((int)Number(command, "direction"));
            success = Text(command, "branchAnchorMessageId") == anchor.Id && Text(command, "branchAnchorParentId") == anchor.ParentId &&
                Number(command, "totalBranches") == branches.Count && direction is 1 or -1 &&
                index >= 0 && index < branches.Count && branches[index].Id == anchor.Id &&
                index + direction >= 0 && index + direction < branches.Count &&
                await runtime.SelectBranchAsync(Target, anchor, branches[index + direction].Id, graph.MessageSelections, token);
        }
        await SettleAsync(command, success);
    }

    private async Task SettleAsync(JsonElement command, bool success, string? text = null)
    {
        var request = Number(command, "actionId");
        var action = Text(command, "type");
        switch (action)
        {
            case "branch": case "delete":
                var graph = runtime.Store.ReadSnapshot(Target);
                await EmitAsync(new { type = "row_action", conversationId, seq, actionId = request, success,
                    path = graph == null ? [] : PathEntries(graph) });
                break;
            case "fork": case "share":
                await EmitAsync(new { type = "page_action", action, conversationId, seq, actionId = request, success, text }); break;
            case "conversation_delete":
                await EmitAsync(new { type = action, conversationId = Text(command, "conversationId"), actionId = request, success });
                break;
        }
    }
}
