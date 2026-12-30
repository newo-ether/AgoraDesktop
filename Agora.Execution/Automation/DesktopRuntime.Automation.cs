using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime : ITaskWorkspace
{
    public bool AutomationToolsEnabled => ReadSwitch("automationToolsEnabled", false);

    private IEnumerable<AgentTool> AutomationTools(string conversation, OpenAiChatConfiguration configuration) =>
        new AutomationToolCatalog(Automation, automationClock, () => AutomationToolsEnabled,
            () => RegisterAutomationProvider(configuration),
            (interval, max, prompt, offered) => StartLoop(conversation, interval, max, prompt, offered, configuration),
            () => StopLoop(conversation)).Definitions(conversation, configuration.Model);

    string? ITaskWorkspace.ActivePromptId => Settings.ReadActivePromptId();

    bool ITaskWorkspace.CanRunTask(string model) =>
        ReadChatModels(model).Configuration is { } config && (model.Length == 0 || config.Model == model);

    Task<IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>> ITaskWorkspace.ReadTaskPreviewsAsync(
        AutomationHistory[] history) => Task.Run(() => Store.ReadTaskPreviews(history.Select(entry => entry.ConversationId)));

    public AutomationStore Automation { get; private set; } = null!;
    private readonly object automationGate = new();
    private AutomationChatCatalog chatCatalog = null!;
    private AutomationScheduler scheduler = null!;
    private TimeProvider automationClock = TimeProvider.System;

    private void InitializeAutomation(TimeProvider? clock)
    {
        automationClock = clock ?? TimeProvider.System;
        Automation = new AutomationStore(Paths.Root, Store, () => new TaskProviderMap(ProviderRoot()));
        chatCatalog = new(Store, Automation);
        Automation.ReconcileStartup(automationClock.GetUtcNow());
        scheduler = new(Automation, automationGate, automationClock,
            (task, now) => BeginTaskAsync(task, false, now), BeginLoopAsync);
        scheduler.Start();
    }

    public string? TaskSource(StoredConversation chat) => chatCatalog.TaskSource(chat);
    internal bool IsChat(StoredConversation chat) => chatCatalog.IsChat(chat);
    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null) =>
        chatCatalog.ReadRemoteSessions(token, page, ids);

    public IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false,
        int? limit = null) => chatCatalog.ReadChatCatalog(creationOrder, requireContent, limit);

    public string? AutomationError => scheduler.AutomationError;
    public event Action<AutomationFailure>? AutomationFailed
    {
        add => scheduler.AutomationFailed += value;
        remove => scheduler.AutomationFailed -= value;
    }

    internal Task TickAutomationAsync() => scheduler.TickAutomationAsync();
    private Task StopAutomationPumpAsync() => scheduler.StopAutomationPumpAsync();
    private Task AwaitAutomationAsync() => scheduler.AwaitAutomationAsync();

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

    public async Task<string?> RunTaskNowAsync(string taskId) =>
        await RunTaskNowAsync(Automation.Tasks.Single(value => value.Id == taskId)).ConfigureAwait(false);

    // ClaimTask compares this exact definition under the automation write lock.
    // Never re-resolve a menu action or a just-saved edit by ID.
    public async Task<string?> RunTaskNowAsync(ScheduledAgentTask task)
    {
        string? conversation = null;
        await scheduler.LaunchAutomationAsync("task:" + task.Id, async () =>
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
                scheduler.Token, BuildTools(conversation, selected, automation: true)).ConfigureAwait(false);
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
                    ResolveInstructions(configuration, loop.ConversationId), BuildTools(loop.ConversationId, configuration, automation: true)), scheduler.Token);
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
            scheduler.ReportAutomationFailure(kind + ":" + source, error);
            Automation.Finish(kind, source, conversation, "failed", run?.Identity.RunId, error.GetType().Name, automationClock.GetUtcNow(), claimed);
        }
        finally { if (kind == "loop") LoopChanged?.Invoke(conversation); }
    }
}
