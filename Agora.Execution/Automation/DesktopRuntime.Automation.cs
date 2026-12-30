using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private Lazy<HashSet<string>> legacyTasks = null!;
    private static string? StoredTask(StoredConversation chat) =>
        chat.Payload.Element.TryGetProperty("taskId", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String
            ? id.GetString() : null;

    // Older runs only carried their ownership in automation history.
    public string? TaskSource(StoredConversation chat)
    {
        if (StoredTask(chat) is { } owner) return owner;
        if (!legacyTasks.Value.Contains(chat.Id)) return null;
        return Automation.History.FirstOrDefault(h => h.Kind == "task" && h.ConversationId == chat.Id)?.SourceId ?? "";
    }

    private IEnumerable<string> TaskChats() => Automation.History.Where(h => h.Kind == "task").Select(h => h.ConversationId);

    // Both header and full-graph reads exclude sync-hidden rows in SQLite.
    // Direct access keeps drafts and child sessions, but never automation work.
    internal bool IsChat(StoredConversation chat) => IsChat(chat, TaskChats());

    private bool IsChat(StoredConversation chat, IEnumerable<string> tasks) =>
        StoredTask(chat) == null && !legacyTasks.Value.Contains(chat.Id) && !tasks.Contains(chat.Id);

    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null)
    {
        var excluded = TaskChats().Concat(legacyTasks.Value).ToHashSet();
        return Store.ReadRemoteSessions(excluded, token, page, ids);
    }

    public IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false,
        int? limit = null)
    {
        if (limit is { } count)
        {
            var excluded = TaskChats().Concat(legacyTasks.Value).ToHashSet();
            return Store.ReadConversations(creationOrder, requireContent, new ChatCatalogPage(count, excluded));
        }
        var chats = Store.ReadConversations(creationOrder, requireContent);
        var tasks = TaskChats().ToHashSet();
        return chats.Where(chat => IsChat(chat, tasks)).ToArray();
    }

    public AutomationStore Automation { get; private set; } = null!;
    private readonly object automationGate = new();
    private readonly Dictionary<string, Task> automationRuns = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource automationStop = new();
    private Task automationPump = Task.CompletedTask;
    private TimeProvider automationClock = TimeProvider.System;
    public string? AutomationError { get; private set; }
    public event Action<AutomationFailure>? AutomationFailed;
    private readonly object failureGate = new();
    private readonly Dictionary<string, AutomationFailure> pendingFailures = new(StringComparer.Ordinal);

    private void ReportAutomationFailure(string key, Exception error)
    {
        if (automationStop.IsCancellationRequested && error is OperationCanceledException) return;
        var now = automationClock.GetUtcNow();
        var failure = new AutomationFailure(key, error.GetType().Name, now);
        bool notify;
        lock (failureGate)
        {
            AutomationError = failure.Code;
            if (pendingFailures.TryGetValue(key, out var pending) && pending.Code == failure.Code) return;
            try { notify = Automation.RecordFailure(failure); }
            catch (Exception)
            {
                // A failed storage operation may make its own diagnostic temporarily
                // unwritable. Retry on the next tick even if that tick has no work.
                pendingFailures[key] = failure;
                notify = true;
            }
        }
        if (notify)
        {
            try { AutomationFailed?.Invoke(failure); }
            catch (Exception) { /* A detached observer cannot interrupt scheduling. */ }
        }
    }

    private void FlushAutomationFailures()
    {
        lock (failureGate)
        {
            if (pendingFailures.Count == 0) return;
            foreach (var failure in pendingFailures.Values.ToArray())
            {
                try { Automation.RecordFailure(failure); }
                catch (Exception) { return; }
                pendingFailures.Remove(failure.Key);
            }
        }
    }

    private void InitializeAutomation(TimeProvider? clock)
    {
        automationClock = clock ?? TimeProvider.System;
        Automation = new AutomationStore(Paths.Root, Store, () => new TaskProviderMap(ProviderRoot()));
        legacyTasks = new Lazy<HashSet<string>>(Store.LegacyTaskChats);
        Automation.ReconcileStartup(automationClock.GetUtcNow());
        automationPump = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(automationStop.Token).ConfigureAwait(false))
                    try { await TickAutomationAsync().ConfigureAwait(false); }
                    catch (Exception error) { ReportAutomationFailure("scheduler", error); }
            }
            catch (OperationCanceledException) when (automationStop.IsCancellationRequested) { }
        });
    }

    // Only an explicitly supplied session configuration may authorize a scheduled Provider call.
    public void RegisterAutomationProvider(OpenAiChatConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        lock (automationGate) bindings.Register(configuration);
    }

    public event Action<string>? LoopChanged;

    public ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles = 10, string? prompt = null) =>
        StartLoop(conversationId, intervalSeconds, maxCycles, prompt, null, null);

    private ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles, string? prompt,
        TaskProviderMap? offered, OpenAiChatConfiguration? source)
    {
        ConversationLoop loop;
        lock (automationGate)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
            var chat = Store.ReadChatHeader(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
            var providers = Automation.TaskProviders;
            var selection = providers.Select(chat.ModelId ?? "");
            if (source != null)
            {
                if (offered!.Select(source.Model) != selection || source.AccountTransport?.Current?.Invoke() == false ||
                    source.CatalogProvider != null && bindings.ForAutomation(source.Model)?.Endpoint != source.Endpoint)
                    throw new InvalidOperationException("The selected provider changed.");
                bindings.Register(source);
            }
            loop = Automation.StartLoop(conversationId, intervalSeconds, maxCycles, prompt, automationClock.GetUtcNow());
            bindings.StartLoop(conversationId, selection);
        }
        LoopChanged?.Invoke(conversationId);
        return loop;
    }
    public void StopLoop(string conversationId)
    {
        lock (automationGate)
        {
            Automation.StopLoop(conversationId);
            bindings.StopLoop(conversationId);
        }
        LoopChanged?.Invoke(conversationId);
    }

    internal async Task TickAutomationAsync()
    {
        if (automationStop.IsCancellationRequested) return;
        FlushAutomationFailures();
        var now = automationClock.GetUtcNow();
        foreach (var task in Automation.Tasks.Where(value => value.Enabled && value.NextFireAt <= now))
            await LaunchAutomationAsync("task:" + task.Id, () => BeginTaskAsync(task, false, now)).ConfigureAwait(false);
        foreach (var loop in Automation.Loops.Where(value => value.Active && value.NextFireAt <= now))
            await LaunchAutomationAsync("loop:" + loop.ConversationId, () => BeginLoopAsync(loop, now)).ConfigureAwait(false);
    }

    private async Task LaunchAutomationAsync(string key, Func<Task<Task?>> begin, bool manual = false)
    {
        TaskCompletionSource reserved;
        lock (automationGate)
        {
            if (automationStop.IsCancellationRequested || automationRuns.ContainsKey(key) || automationRuns.Count >= 2) return;
            reserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            automationRuns.Add(key, reserved.Task);
        }
        try
        {
            var pending = await begin().ConfigureAwait(false);
            _ = CompleteAsync(pending);
        }
        catch (Exception error)
        {
            lock (automationGate) automationRuns.Remove(key);
            reserved.TrySetResult();
            ReportAutomationFailure(key, error);
            if (manual) throw;
        }
        async Task CompleteAsync(Task? pending)
        {
            try { if (pending is not null) await pending.ConfigureAwait(false); }
            catch (Exception error) { ReportAutomationFailure(key, error); }
            finally { lock (automationGate) automationRuns.Remove(key); reserved.TrySetResult(); }
        }
    }

    public async Task<string?> RunTaskNowAsync(string taskId) =>
        await RunTaskNowAsync(Automation.Tasks.Single(value => value.Id == taskId)).ConfigureAwait(false);

    // ClaimTask compares this exact definition under the automation write lock.
    // Never re-resolve a menu action or a just-saved edit by ID.
    public async Task<string?> RunTaskNowAsync(ScheduledAgentTask task)
    {
        string? conversation = null;
        await LaunchAutomationAsync("task:" + task.Id, async () =>
        {
            var pending = await BeginTaskAsync(task, true, automationClock.GetUtcNow(), id => conversation = id).ConfigureAwait(false);
            return pending;
        }, manual: true).ConfigureAwait(false);
        return conversation;
    }

    private async Task<Task?> BeginTaskAsync(ScheduledAgentTask task, bool manual, DateTimeOffset now, Action<string>? accepted = null)
    {
        var conversation = Guid.NewGuid().ToString("N");
        if (!Automation.ClaimTask(task, conversation, now, manual)) return null;
        try
        {
            accepted?.Invoke(conversation);
            OpenAiChatConfiguration? configuration;
            lock (automationGate)
            {
                string? model = task.Model;
                if (model.Length == 0)
                {
                    var root = ProviderRoot();
                    model = Text(root, "activeProvider") + ":" + Text(root, "activeModel");
                }
                else if (model.Contains(':')) model = Automation.TaskProviders.Resolve(task.Selection);
                configuration = model == null ? null : bindings.ForAutomation(model);
            }
            if (configuration is null)
            {
                Automation.Finish("task", task.Id, conversation, "failed", null, "Session Provider configuration is required.", now);
                return null;
            }
            var selected = configuration.WithSystemPrompt(_ => ValueTask.FromResult<string?>(task.SystemPrompt));
            var request = BuildAutomationRequest(conversation, task.Prompt, selected, "task", task.Id);
            var instructions = task.SystemPromptId is null && task.SystemPrompt.Length > 0
                ? ResolveInstructions(selected)
                : ResolveInstructions(selected, conversation, task.SystemPromptId);
            var run = await generation.SendAsync(Host.OpenConversation(conversation), request, instructions,
                automationStop.Token, BuildTools(conversation, selected, automation: true)).ConfigureAwait(false);
            return ObserveAutomationAsync("task", task.Id, conversation, run);
        }
        catch (Exception error)
        {
            Automation.Finish("task", task.Id, conversation, "failed", null, error.GetType().Name, automationClock.GetUtcNow());
            throw;
        }
    }

    private async Task<Task?> BeginLoopAsync(ConversationLoop loop, DateTimeOffset now)
    {
        var session = Host.OpenConversation(loop.ConversationId);
        // The mailbox makes the final FIFO check, persistent occurrence claim and Send one decision.
        return await session.InvokeAsync(() =>
        {
            if (!session.CanAdmitAutomation) return null;
            var chat = Store.ReadChatHeader(loop.ConversationId);
            if (chat is null) { StopLoop(loop.ConversationId); return null; }
            OpenAiChatConfiguration? configuration;
            ConversationLoop? claimed;
            lock (automationGate)
            {
                configuration = bindings.ForLoop(loop.ConversationId, chat.ModelId, Automation.TaskProviders);
                if (configuration is null) return null;
                claimed = Automation.ClaimLoop(loop, now);
                if (claimed is null) return null;
                if (!claimed.Active) bindings.StopLoop(loop.ConversationId);
            }
            try
            {
                LoopChanged?.Invoke(loop.ConversationId);
                var request = BuildAutomationRequest(loop.ConversationId, loop.Prompt, configuration, "loop");
                var run = session.StartAutomation(request, context => generation.ExecuteAutomationAsync(context,
                    ResolveInstructions(configuration, loop.ConversationId), BuildTools(loop.ConversationId, configuration, automation: true)), automationStop.Token);
                return ObserveAutomationAsync("loop", loop.ConversationId, loop.ConversationId, run, claimed);
            }
            catch (Exception error)
            {
                Automation.Finish("loop", loop.ConversationId, loop.ConversationId, "failed", null,
                    error.GetType().Name, automationClock.GetUtcNow(), claimed);
                throw;
            }
        }).ConfigureAwait(false);
    }

    private DirectSendRequest BuildAutomationRequest(string conversation, string prompt, OpenAiChatConfiguration configuration,
        string requestKind, string? taskId = null)
    {
        // Android TaskExecutionEngine: an automation prompt carries the source its run kind stamps.
        var payload = new JsonObject { ["text"] = prompt };
        if (MessageSource.Encode(MessageSource.ForAutomationRequestKind(requestKind)) is { } source)
            payload["source"] = source;
        var ordinary = BuildRequest(conversation, new JsonObjectPayload(payload.ToJsonString()), configuration, null, taskId: taskId);
        return new DirectSendRequest(conversation, ordinary.Input, configuration.Model, ordinary.ParentMessageId,
            ordinary.ParentRunId, ordinary.NewConversation, ordinary.ConversationModelId, touchConversation: false,
            expectedSelections: ordinary.ExpectedSelections);
    }

    private async Task ObserveAutomationAsync(string kind, string source, string conversation, ExecutionRun? run, ConversationLoop? claimed = null)
    {
        try
        {
            if (run is null) { Automation.Finish(kind, source, conversation, "busy", null, null, automationClock.GetUtcNow(), claimed); return; }
            var result = await run.Completion.ConfigureAwait(false);
            Automation.Finish(kind, source, conversation, result.Persisted ? result.Status.ToString().ToLowerInvariant() : "failed",
                run.Identity.RunId, result.Error?.GetType().Name, automationClock.GetUtcNow(), claimed);
        }
        catch (Exception error)
        {
            ReportAutomationFailure(kind + ":" + source, error);
            Automation.Finish(kind, source, conversation, "failed", run?.Identity.RunId, error.GetType().Name, automationClock.GetUtcNow(), claimed);
        }
        finally { if (kind == "loop") LoopChanged?.Invoke(conversation); }
    }

    private async Task StopAutomationPumpAsync()
    {
        await automationStop.CancelAsync().ConfigureAwait(false);
        await automationPump.ConfigureAwait(false);
    }
    private async Task AwaitAutomationAsync()
    {
        Task[] pending;
        lock (automationGate) pending = automationRuns.Values.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        FlushAutomationFailures();
        automationStop.Dispose();
    }
}
