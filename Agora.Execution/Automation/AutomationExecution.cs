using Agora.Storage;

namespace Agora.Execution;

// The scheduler reserves a launch. The execution owner claims its durable
// occurrence and observes exactly that run even if the definition changes.
internal sealed class AutomationExecution
{
    private readonly RuntimeHost host;
    private readonly IConversationHeaders store;
    private readonly ProviderPublication providers;
    private readonly AutomationStore automation;
    private readonly TimeProvider clock;
    private readonly AutomationGeneration generation;
    internal AutomationScheduler Scheduler { get; }
    internal AutomationChatCatalog Catalog { get; }

    internal AutomationExecution(RuntimeHost host, IAutomationCatalogStore store, ProviderPublication providers,
        AutomationStore automation, TimeProvider clock, AutomationGeneration generation)
    {
        this.host = host;
        this.store = store;
        this.providers = providers;
        this.automation = automation;
        this.clock = clock;
        this.generation = generation;
        Catalog = new(store, automation);
        automation.ReconcileStartup(clock.GetUtcNow());
        Scheduler = new(automation, providers.Gate, clock,
            (task, now) => BeginTaskAsync(task, false, now), BeginLoopAsync);
    }

    internal IEnumerable<AgentTool> Definitions(string conversation, OpenAiChatConfiguration configuration,
        Func<bool> enabled, ConversationLoop? claim) =>
        new AutomationToolCatalog(automation, clock, enabled,
            () => RegisterAutomationProvider(configuration),
            (interval, max, prompt, offered) => StartLoop(conversation, interval, max, prompt, offered, configuration),
            () => StopLoop(conversation, claim)).Definitions(conversation, configuration.Model, claim);

    // Only an explicitly supplied session configuration may authorize a scheduled Provider call.
    internal void RegisterAutomationProvider(OpenAiChatConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        lock (providers.Gate) providers.Bindings.Register(configuration);
    }

    internal event Action<string>? LoopChanged;

    internal ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles = 10, string? prompt = null) =>
        StartLoop(conversationId, intervalSeconds, maxCycles, prompt, null, null);

    private ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles, string? prompt,
        TaskProviderMap? offered, OpenAiChatConfiguration? source)
    {
        ConversationLoop loop;
        lock (providers.Gate)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
            var chat = store.ReadChatHeader(conversationId) ?? throw new InvalidOperationException("Conversation is missing.");
            var map = automation.TaskProviders;
            var selection = map.Select(chat.ModelId ?? "");
            if (source != null)
            {
                if (offered!.Select(source.Model) != selection || source.AccountTransport?.Current?.Invoke() == false ||
                    source.CatalogProvider != null && providers.Bindings.ForAutomation(source.Model)?.Endpoint != source.Endpoint)
                    throw new InvalidOperationException("The selected provider changed.");
                providers.Bindings.Register(source);
            }
            loop = automation.StartLoop(conversationId, intervalSeconds, maxCycles, prompt, clock.GetUtcNow());
            providers.Bindings.StartLoop(conversationId, selection);
        }
        LoopChanged?.Invoke(conversationId);
        return loop;
    }

    internal bool StopLoop(string conversationId, ConversationLoop? claim = null)
    {
        lock (providers.Gate)
        {
            if (!automation.TryStopLoop(conversationId, claim)) return false;
            providers.Bindings.StopLoop(conversationId);
        }
        LoopChanged?.Invoke(conversationId);
        return true;
    }

    internal async Task<string?> RunTaskNowAsync(string taskId) =>
        await RunTaskNowAsync(automation.Tasks.Single(value => value.Id == taskId)).ConfigureAwait(false);

    // ClaimTask compares this exact definition under the automation write lock.
    // Never re-resolve a menu action or a just-saved edit by ID.
    internal async Task<string?> RunTaskNowAsync(ScheduledAgentTask task)
    {
        string? conversation = null;
        await Scheduler.LaunchAutomationAsync("task:" + task.Id,
            () => BeginTaskAsync(task, true, clock.GetUtcNow(), id => conversation = id),
            manual: true).ConfigureAwait(false);
        return conversation;
    }

    private async Task<Task?> BeginTaskAsync(ScheduledAgentTask task, bool manual, DateTimeOffset now, Action<string>? accepted = null)
    {
        var conversation = Guid.NewGuid().ToString("N");
        if (!automation.ClaimTask(task, conversation, now, manual)) return null;
        try
        {
            accepted?.Invoke(conversation);
            OpenAiChatConfiguration? configuration;
            lock (providers.Gate)
            {
                string? model = task.Model;
                if (model.Length == 0)
                {
                    var root = providers.ReadRoot();
                    model = ProviderCatalogJson.Text(root, "activeProvider") + ":" + ProviderCatalogJson.Text(root, "activeModel");
                }
                else if (model.Contains(':')) model = automation.TaskProviders.Resolve(task.Selection);
                configuration = model == null ? null : providers.Bindings.ForAutomation(model);
            }
            if (configuration is null)
            {
                automation.Finish("task", task.Id, conversation, "failed", null, "Session Provider configuration is required.", now);
                return null;
            }
            var run = await generation.ExecuteTaskAsync(host, conversation, task, configuration, Scheduler.Token).ConfigureAwait(false);
            return ObserveAutomationAsync("task", task.Id, conversation, run);
        }
        catch (Exception error)
        {
            automation.Finish("task", task.Id, conversation, "failed", null, error.GetType().Name, clock.GetUtcNow());
            throw;
        }
    }

    private async Task<Task?> BeginLoopAsync(ConversationLoop loop, DateTimeOffset now)
    {
        var session = host.OpenConversation(loop.ConversationId);
        // The mailbox makes the final FIFO check, persistent occurrence claim and Send one decision.
        return await session.InvokeAsync(() =>
        {
            if (!session.CanAdmitAutomation) return null;
            var chat = store.ReadChatHeader(loop.ConversationId);
            if (chat is null) { StopLoop(loop.ConversationId); return null; }
            OpenAiChatConfiguration? configuration;
            ConversationLoop? claimed;
            lock (providers.Gate)
            {
                configuration = providers.Bindings.ForLoop(loop.ConversationId, chat.ModelId, automation.TaskProviders);
                if (configuration is null) return null;
                claimed = automation.ClaimLoop(loop, now);
                if (claimed is null) return null;
                if (!claimed.Active) providers.Bindings.StopLoop(loop.ConversationId);
            }
            try
            {
                LoopChanged?.Invoke(loop.ConversationId);
                var run = generation.ExecuteLoop(session, claimed, configuration, Scheduler.Token);
                return ObserveAutomationAsync("loop", loop.ConversationId, loop.ConversationId, run, claimed);
            }
            catch (Exception error)
            {
                automation.Finish("loop", loop.ConversationId, loop.ConversationId, "failed", null,
                    error.GetType().Name, clock.GetUtcNow(), claimed);
                throw;
            }
        }).ConfigureAwait(false);
    }

    private async Task ObserveAutomationAsync(string kind, string source, string conversation, ExecutionRun? run, ConversationLoop? claimed = null)
    {
        try
        {
            if (run is null) { automation.Finish(kind, source, conversation, "busy", null, null, clock.GetUtcNow(), claimed); return; }
            var result = await run.Completion.ConfigureAwait(false);
            automation.Finish(kind, source, conversation, result.Persisted ? result.Status.ToString().ToLowerInvariant() : "failed",
                run.Identity.RunId, result.Error?.GetType().Name, clock.GetUtcNow(), claimed);
        }
        catch (Exception error)
        {
            Scheduler.ReportAutomationFailure(kind + ":" + source, error);
            automation.Finish(kind, source, conversation, "failed", run?.Identity.RunId, error.GetType().Name, clock.GetUtcNow(), claimed);
        }
        finally { if (kind == "loop") LoopChanged?.Invoke(conversation); }
    }
}
