using System.Text.Json;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// Application composition owns resources; conversation lifecycle stays in RuntimeHost.
public sealed partial class DesktopRuntime : IAsyncDisposable, IChatAlertSource,
    IArchiveTransfer, IDesktopFeedback, ISystemPromptCatalog, IVoiceProfiles, ISpeechService
{
    public DesktopDataPaths Paths { get; }
    public DesktopSettingsStore Settings { get; }
    public SqliteConversationStore Store { get; }
    public RuntimeHost Host { get; }
    public DesktopRemoteServices RemoteServices { get; }
    public BranchCommands Branches { get; }
    internal CompactCommands Compaction { get; }
    public ComposerTextWriter DraftWriter { get; }
    internal ComposerImports Imports { get; }
    public McpRegistry Mcp { get; }
    public LocalShellJobs ShellJobs { get; }
    public ShellConfirmationController ShellConfirmation { get; }
    public bool ShellEnabled => ReadSwitch("shellEnabled", true);
    public bool ShellConfirmEnabled => ReadSwitch("shellConfirmEnabled", true);
    public bool NotifyReplies => ReadSwitch(NotificationPreferences.Replies, NotificationPreferences.EnabledByDefault);
    public bool NotifyTasks => ReadSwitch(NotificationPreferences.Tasks, NotificationPreferences.EnabledByDefault);
    IEnumerable<(string ChatId, bool FromAutomation, string RequestId, bool Approval)> IChatAlertSource.PendingAlerts
    {
        get
        {
            if (ShellConfirmation.Pending is { } approval)
                yield return (approval.ConversationId, approval.FromAutomation, "shell:" + approval.Id, true);
            foreach (var set in Questions.Requests)
                yield return (set.ConversationId, set.FromAutomation, "question:" + set.Id, false);
        }
    }
    private bool ReadSwitch(string name, bool fallback)
    {
        var settings = Settings.Read().Element;
        return settings.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;
    }
    private readonly HttpClient http;
    private readonly OpenAiChatGeneration generation;
    private readonly bool ownsHttp;
    private Task? disposal;
    private readonly object disposalGate = new();

    // In-flight snapshots for the display thread. Every update carries its conversation id.
    public event Action<StreamingCheckpointUpdate>? StreamingCheckpoint
    {
        add => Host.StreamingCheckpoint += value;
        remove => Host.StreamingCheckpoint -= value;
    }

    public DesktopRuntime(DesktopDataPaths paths, HttpClient? httpClient = null, TimeProvider? clock = null,
        IProviderKeyVault? providerVault = null)
    {
        providerKeys = new(providerVault ?? new MemoryProviderKeyVault(), automationGate);
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        // Only the system vault composition can enable LAN binding and OS credentials.
        RemoteServices = new(this, providerVault is ISystemProviderKeyVault);
        Directory.CreateDirectory(paths.Root);
        Settings = new DesktopSettingsStore(paths);
        MigrateCompactPrompt();
        InitializeInstructions();
        ShellJobs = new LocalShellJobs(paths.Root);
        ShellConfirmation = new ShellConfirmationController(() => ShellConfirmEnabled);
        Store = new SqliteConversationStore(paths.Database);
        MarkdownMedia = new MarkdownMedia(this);
        DraftWriter = new ComposerTextWriter(Store);
        Imports = new ComposerImports(Store, Settings, paths.Root,
            (owner, type) => AttachmentAsFile(type) && CanLinkAttachments(owner), NotifyDraft);
        Usage = new UsageLedger(paths.Root);
        Host = new RuntimeHost(Store) { AgentSlots = new AgentCapacity(() => SubagentConcurrent) };
        ownsHttp = httpClient is null;
        http = httpClient ?? CreateNetworkClient();
        Mcp = new McpRegistry(http);
        McpServers = new(Settings, Mcp);
        ShellDevices = new(Settings, new ShellCredentialStore(Settings, paths.Root, LocalProtection), http);
        generation = new OpenAiChatGeneration(Store, MeteredClient());
        generation.ToolBoundaryPreparation = PrepareAfterToolsAsync;
        Branches = new BranchCommands(this);
        Compaction = new(Store, Host, generation, (config, id) => ResolveInstructions(config, id),
            Tools, CompactInputCapacity, ReadContextOptions, CompactConfiguration);
        // Nothing in this process owns a run yet, so every durable live row belongs to a
        // process that is gone. Settle them before automation or the UI can read them.
        RecoverOrphanedRuns();
        InitializeAutomation(clock);
        Backups = new DesktopBackupScheduler(Settings, ExportArchiveAsync, clock);
        InitializeAccounts(clock);
    }

    private void RecoverOrphanedRuns()
    {
        long at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var conversationId in Store.ReadGeneratingConversations())
        {
            if (Store.ReadSnapshot(conversationId) is not { } snapshot) continue;
            foreach (var run in snapshot.Runs.Where(run => run.IsLive))
                Store.RecoverOrphan(new RunRecoverySnapshot(conversationId, run.Id, run.CurrentPass, run.Status), at);
        }
    }

    public async Task<DurableGraphSnapshot?> OpenAsync(string conversationId, CancellationToken token = default)
    {
        var session = Host.OpenConversation(conversationId);
        var snapshot = Store.ReadSnapshot(conversationId);
        if (snapshot is null) return null;
        if (await session.ReadStateAsync().ConfigureAwait(false) is RunState.Idle)
        {
            foreach (var run in snapshot.Runs.Where(r => r.IsLive))
                await session.RecoverAsync(new RunRecoverySnapshot(conversationId, run.Id, run.CurrentPass, run.Status), token).ConfigureAwait(false);
        }
        if (SqliteConversationStore.AgentParent(snapshot.Conversation) is { } parent)
            session.OnSettled = _ => QueueAgentDelivery(parent);
        else if (SubagentsEnabled)
        {
            foreach (var child in Store.ReadAgents(conversationId))
            {
                var childSession = Host.OpenConversation(child.Id);
                childSession.OnSettled = _ => QueueAgentDelivery(conversationId);
                if (await childSession.ReadStateAsync().ConfigureAwait(false) is RunState.Idle && Store.ReadSnapshot(child.Id) is { } graph)
                    foreach (var live in graph.Runs.Where(r => r.IsLive))
                        await childSession.RecoverAsync(new RunRecoverySnapshot(child.Id, live.Id, live.CurrentPass, live.Status), token).ConfigureAwait(false);
            }
            await DeliverAgentResultsAsync(conversationId).ConfigureAwait(false);
        }
        return Store.ReadSnapshot(conversationId);
    }

    internal PreparedGuidance PrepareBranchInput(DirectSendRequest request, OpenAiChatConfiguration configuration) =>
        generation.Prepare(request, ResolveInstructions(configuration, request.ConversationId), Tools(request.ConversationId, configuration));

    public Task<ExecutionRun?> SendAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        string? parentMessageId = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var request = BuildRequest(conversationId, new JsonObjectPayload(JsonSerializer.Serialize(new { text })), configuration, parentMessageId);
        return generation.SendAsync(Host.OpenConversation(conversationId), request, ResolveInstructions(configuration, conversationId), token, Tools(conversationId, configuration));
    }

    public async Task<ExecutionRun?> CompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount = DesktopContextOptions.DefaultRetainCount, string compactPrompt = CompactDefaults.Prompt,
        bool preserveSystemPrompt = true, CancellationToken token = default, StoredMessage? expectedReplacement = null,
        bool automatic = false)
    {
        var prepared = await Compaction.PrepareAsync(conversationId, configuration, retainCount, compactPrompt,
            preserveSystemPrompt, token, expectedReplacement, automatic).ConfigureAwait(false);
        return prepared is null ? null : await Host.OpenConversation(conversationId)
            .SendAsync(prepared.Request, prepared.Worker, token).ConfigureAwait(false);
    }

    public Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null) =>
        Compaction.DeleteAsync(conversationId, messageId, expected, token);

    public Task<SendReceipt> SendOrQueueAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        CancellationToken token = default) => SendInputOrQueueAsync(conversationId,
            new JsonObjectPayload(JsonSerializer.Serialize(new { text })), configuration, token);

    public Task<SendReceipt> SendInputOrQueueAsync(string conversationId, JsonObjectPayload input, OpenAiChatConfiguration configuration,
        CancellationToken token = default)
    {
        UserInputPayload.Validate(input);
        return SendChatInputAsync(conversationId, input, configuration, null, token);
    }

    private async Task<SendReceipt> SendChatInputAsync(string id, JsonObjectPayload input, OpenAiChatConfiguration selected,
        DraftConsumption? consumption, CancellationToken token, VoiceAdmission? voice = null,
        RemoteInputIdentity? remote = null)
    {
        // Queue items carry input. Resolve the request and its worker together at mailbox claim,
        // so changing model or tools never redirects an in-flight Run or reuses an old key.
        OpenAiChatConfiguration Current()
        {
            if (selected.Model == selected.ApiModel) return selected;
            var model = Store.ReadConversationModel(id) ?? selected.Model;
            return ReadChatModels(model).Configuration
                ?? throw new InvalidOperationException("Select an available model to send this message.");
        }

        PreparedGuidance Build(JsonObjectPayload batch, DraftConsumption? direct)
        {
            var config = Current();
            var request = BuildRequest(id, batch, config, null, direct);
            if (remote != null && remote.Existing != (request.NewConversation == null)) throw new InvalidOperationException();
            return generation.Prepare(request, ResolveInstructions(config, id), Tools(id, config));
        }

        var receipt = await Host.OpenConversation(id).SendOrQueueBatchAsync(input, Build,
            CompactEnabledByDefaultOrSetting ? () => PrepareAutomaticCompactAsync(id, Current()) : null, token,
            requiresExistingHistory: true, voice: voice, remote: remote, draft: consumption,
            admissionClosed: remote == null && consumption == null ? default : RemoteServices.Stopping).ConfigureAwait(false);
        // Android DirectAcceptedInputEffectExecutor / QueuedGuidanceDrainExecutor: every accepted
        // user input increments the sent-message counter that gates the rating prompt.
        if (receipt.Run is not null || receipt.Queued)
        {
            // Admission has already transferred ownership. A rating preference
            // write cannot revoke a receipt or authorize another send.
            try { IncrementMessagesSent(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidDataException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("Message counter update failed ({0})", error.GetType().Name);
            }
        }
        return receipt;
    }

    private DirectSendRequest BuildRequest(string conversationId, JsonObjectPayload input,
        OpenAiChatConfiguration configuration, string? parentMessageId, DraftConsumption? consumption = null, string? taskId = null)
    {
        var text = input.Element.GetProperty("text").GetString()!;
        if (string.IsNullOrWhiteSpace(text)) text = "New Chat";
        var graph = Store.ReadSnapshot(conversationId);
        var selected = graph is null ? [] : SelectedMessages(graph);
        var parent = parentMessageId is null ? selected.LastOrDefault() :
            graph?.Messages.SingleOrDefault(m => m.Id == parentMessageId)
                ?? throw new ArgumentException("Selected parent is missing.", nameof(parentMessageId));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new DirectSendRequest(conversationId,
            input, configuration.Model, parent?.Id, parent?.RunId,
            graph is null ? new StoredConversation(conversationId, InitialTitle(text), null, now, now, payload: NewConversationPrompt(conversationId, taskId)) : null,
            graph?.Conversation.ModelId == configuration.Model ? null : configuration.Model, expectedSelections: graph?.MessageSelections, draftConsumption: consumption);
    }

    public static IReadOnlyList<StoredMessage> SelectedMessages(DurableGraphSnapshot graph)
    {
        var byId = new Dictionary<string, StoredMessage>(graph.Messages.Count, StringComparer.Ordinal);
        var childrenByParent = new Dictionary<string, List<StoredMessage>>(graph.Messages.Count, StringComparer.Ordinal);
        foreach (var row in graph.Messages)
        {
            byId[row.Id] = row;
            string key = row.ParentId ?? "";
            if (!childrenByParent.TryGetValue(key, out var siblings)) childrenByParent[key] = siblings = [];
            siblings.Add(row);
        }
        var branchBearing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in graph.Messages)
        {
            if (!IsVisibleMessage(row)) continue;
            string? cursor = row.Id;
            while (cursor is not null && branchBearing.Add(cursor))
                cursor = byId.TryGetValue(cursor, out var current) ? current.ParentId : null;
        }
        var selectionsByParent = new Dictionary<string, BranchSelection>(StringComparer.Ordinal);
        foreach (var selection in graph.MessageSelections)
        {
            string key = selection.ParentId ?? "";
            if (!selectionsByParent.TryAdd(key, selection))
                throw new InvalidOperationException("Sequence contains more than one matching element.");
        }
        var result = new List<StoredMessage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string parent = "";
        while (true)
        {
            if (!childrenByParent.TryGetValue(parent, out var children) || children.Count == 0) break;
            var candidates = children.Where(m => branchBearing.Contains(m.Id)).ToArray();
            if (candidates.Length == 0) break;
            selectionsByParent.TryGetValue(parent, out var selection);
            StoredMessage child;
            if (selection is null)
                child = candidates.OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).First();
            else
            {
                var matched = children.SingleOrDefault(m => m.Id == selection.ChildId)
                    ?? throw new InvalidDataException("Selected message edge is missing.");
                child = branchBearing.Contains(matched.Id) ? matched
                    : candidates.OrderBy(m => m.Timestamp).ThenBy(m => m.Id, StringComparer.Ordinal).First();
            }
            if (!seen.Add(child.Id)) throw new InvalidDataException("Selected message path is cyclic.");
            result.Add(child);
            parent = child.Id;
        }
        return result.AsReadOnly();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (disposalGate)
        {
            if (disposal is not null) return new(disposal);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
            Interlocked.Exchange(ref exiting, 1);
        }
        _ = CloseAsync(completion);
        return new(completion.Task);
    }

    private int exiting;

    private async Task CloseAsync(TaskCompletionSource completion)
    {
        // Drain in dependency order, even when one service cannot flush its last write.
        List<Exception> failures = [];
        async Task Drain(Func<Task> close)
        {
            try { await close().ConfigureAwait(false); }
            catch (Exception failure) { failures.Add(failure); }
        }

        var remote = RemoteServices.CloseAsync();
        var accounts = accountActions.CloseAsync();
        var credentials = providerKeys.CloseAsync();
        var imports = Imports.CloseAsync();
        await Drain(() => remote).ConfigureAwait(false);
        await Drain(async () => await MarkdownMedia.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Drain(() => accounts).ConfigureAwait(false);
        await Drain(() => credentials).ConfigureAwait(false);
        await Drain(Backups.StopAsync).ConfigureAwait(false);
        await Drain(() => imports).ConfigureAwait(false);
        await Drain(StopAutomationPumpAsync).ConfigureAwait(false);
        await Drain(async () => await Host.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Drain(AwaitAutomationAsync).ConfigureAwait(false);
        await Drain(async () => await ShellJobs.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        ShellDevices.Close();
        McpServers.Close();
        await Drain(async () => await Mcp.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Drain(DraftWriter.CloseAsync).ConfigureAwait(false);
        await Drain(async () => await Usage.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        try { if (ownsHttp) http.Dispose(); }
        catch (Exception error) { failures.Add(error); }
        try { Store.Dispose(); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count == 0) completion.TrySetResult();
        else completion.TrySetException(failures);
    }
}
