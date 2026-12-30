using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// Application composition owns resources; conversation lifecycle stays in RuntimeHost.
public sealed class DesktopRuntime : IAsyncDisposable, IChatAlertSource,
    IArchiveTransfer, IDesktopFeedback, ISystemPromptCatalog, IVoiceProfiles, ISpeechService, ITaskWorkspace,
    IGenerationSettings, IContextSettings, ITitleSettings, IAgentSettings, IImageModels, IAppearanceSettings,
    IProviderCatalogEditor, IProviderAccounts, IProviderModelSync, IModelSettings
{
    public DesktopDataPaths Paths { get; }
    public DesktopSettingsStore Settings { get; }
    public SqliteConversationStore Store { get; }
    public RuntimeHost Host { get; }
    public DesktopRemoteServices RemoteServices { get; }
    public Sync.PeerSyncService? BrowserSync
    {
        get => RemoteServices.BrowserSync;
        set => RemoteServices.BrowserSync = value;
    }

    public void PublishWebUiTheme(string css) => RemoteServices.PublishWebUiTheme(css);

    public BranchCommands Branches { get; }
    internal CompactCommands Compaction => context.Compaction;
    public ComposerTextWriter DraftWriter { get; }
    internal ComposerImports Imports => composer.Imports;
    public McpRegistry Mcp { get; }
    public LocalShellJobs ShellJobs { get; }
    public ShellConfirmationController ShellConfirmation { get; }
    public MarkdownMedia MarkdownMedia { get; }

    public bool ShellEnabled => controls.ShellEnabled;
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

    private readonly ProviderPublication providerState;
    private readonly ProviderConnections connections;
    private readonly ModelCatalogOperations modelCatalog;
    private readonly ChatModelChanges chatModels;
    private readonly ChatControls controls;
    internal FiloChat Filo { get; }
    private readonly VoiceProfiles voiceProfiles;
    private readonly ImageTools imageTools;
    private readonly SubagentToolSet agents;
    private readonly AutomationExecution automation;
    private readonly HttpClient http;
    private readonly PromptLibrary library;
    private readonly ChatToolPolicy policy;
    private readonly ChatToolCatalog catalog;
    private readonly GenerationProjection projection;
    private readonly ContextPreparation context;
    private readonly ChatAdmission admission;
    private readonly ComposerCommands composer;
    private readonly ChatTitlePreferences titlePreferences;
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
        var automationGate = new object();
        var providerKeys = new ProviderKeyStore(providerVault ?? new MemoryProviderKeyVault(), automationGate);
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        // Only the system vault composition can enable LAN binding and OS credentials.
        RemoteServices = new(this, providerVault is ISystemProviderKeyVault);
        Directory.CreateDirectory(paths.Root);
        Settings = new DesktopSettingsStore(paths);
        providerState = new(automationGate, providerKeys, Settings, IsExiting);
        connections = new(providerState);
        Preferences.MigrateCompactPrompt();
        library = new(paths.Root, ReadSwitch);
        ShellJobs = new LocalShellJobs(paths.Root);
        ShellConfirmation = new ShellConfirmationController(() => ShellConfirmEnabled);
        Store = new SqliteConversationStore(paths.Database);
        DraftWriter = new ComposerTextWriter(Store);
        composer = new(Store, Settings, paths.Root, AttachmentAsFile, CanLinkAttachments, NotifyDraft,
            IsExiting, AdmitComposerAsync);
        Usage = new UsageLedger(paths.Root);
        Host = new RuntimeHost(Store) { AgentSlots = new AgentCapacity(() => SubagentConcurrent) };
        controls = new(Store, Host, Preferences, Prompts, ReadSwitch);
        policy = new(Settings, Store, controls, ReadSwitch);
        ownsHttp = httpClient is null;
        http = httpClient ?? CreateNetworkClient();
        voiceProfiles = new(providerState, connections, http);
        modelCatalog = new(providerState, connections, http);
        chatModels = new(providerState, Host, Store);
        titlePreferences = new(Settings, modelCatalog, ReadSwitch);
        agents = new(Host, Store,
            new SubagentPolicy(Settings, modelCatalog, id => !ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("subagent")),
            () => TreeDeletion, EnqueueAgentInput, IsExiting);
        Filo = new(new FiloModels(modelCatalog, Settings, controls, ChatTools,
                id => BlockedPrompts.Contains(id), (id, config, token) => EstimateContextAsync(id, config, token)),
            controls, Store, chatModels, RemoteServices.Stopping,
            () => new FiloInput(Paths.Root, Store, Imports, AttachmentAsFile, CanLinkAttachments),
            AdmitFiloAsync);
        Mcp = new McpRegistry(http);
        McpServers = new(Settings, Mcp);
        ShellDevices = new(Settings, new ShellCredentialStore(Settings, paths.Root, LocalProtection), http);
        var shellAccess = new ShellToolAccess(ShellDevices, () => LocalShellEnabled, id => ShellEnabled && ChatSwitch(id, "shellEnabled"));
        var shellTools = new ShellToolSet(shellAccess, ShellJobs, ShellConfirmation,
            new ShellTransfers(paths.Root, shellAccess, ShellConfirmation), IsExiting);
        MarkdownMedia = new(paths.Root, Store, () => ReadAppearanceOptions().ParseInlineDollarMath,
            shellAccess.ReadConchPictureAsync);
        imageTools = new(providerState, connections, http, shellAccess,
            policy.CanLinkAttachments,
            id => ChatToolGroups.DisabledGroups(controls.ChatSettings(id)).Contains("image"), MeteredClient);
        catalog = CreateToolCatalog(shellTools);
        projection = new(Store, Settings, controls, library, policy, imageTools, paths.Root);
        var generation = new OpenAiChatGeneration(Store, MeteredClient());
        context = new(Store, Settings, Host, generation, projection, catalog, modelCatalog, policy);
        generation.ToolBoundaryPreparation = context.PrepareAfterToolsAsync;
        var requests = new ChatRequestFactory(Store, controls, projection, catalog);
        admission = new(Host, generation, requests, modelCatalog, context, RemoteServices.Stopping, IncrementMessagesSent);
        Branches = new(Host, Store, paths.Root, admission, () => TreeDeletion, ActiveLoop);
        Automation = new(paths.Root, Store, () => new TaskProviderMap(providerState.ReadRoot()));
        automation = new(Host, Store, providerState, Automation, clock ?? TimeProvider.System,
            new AutomationGeneration(generation,
                (id, input, model, task) => requests.BuildRequest(id, input, model, null, taskId: task),
                projection.ResolveInstructions, (id, config) => BuildTools(id, config, automation: true)));
        automation.Scheduler.Start();
        Backups = new DesktopBackupScheduler(Settings, ExportArchiveAsync, clock);
        providerState.Accounts.Initialize(Paths.Root, LocalProtection, http, clock);
    }

    private ChatToolCatalog CreateToolCatalog(ShellToolSet shell)
    {
        var history = new ConversationHistoryTools(Store, policy.CanReadHistory, () => ReadChatCatalog(),
            ReadGeneratingConversations, () => SearchMatchLimit, () => SearchContextWindow);
        var web = new WebSearchTools(() => SearchConfiguration, chat => ChatSwitch(chat, "webSearchEnabled"),
            () => WebSearchLimit, http, ownsHttp ? publicOnly => CreateNetworkClient(web: true, publicOnly) : null);
        var plans = new ConversationPlanTools(Host, Store, () => TodoEnabled, () => GoalEnabled,
            chat => !ChatToolGroups.DisabledGroups(controls.ChatSettings(chat)).Contains("todo"));
        var interactive = new InteractionTools(plans, controls, agents, () => automation, Questions, McpServers, policy,
            (id, input, config) => SendInputOrQueueAsync(id, input, config));
        return new(controls, policy, library, history, web, shell, imageTools, interactive);
    }

    // Delayed callbacks bind the queue after service construction. They may
    // only be invoked once the runtime has published the complete graph.
    private bool IsExiting() => Volatile.Read(ref exiting) != 0;
    private bool CanLinkAttachments(string id) => policy.CanLinkAttachments(id);
    private bool ActiveLoop(string id) => Automation.Loops.Any(loop => loop.ConversationId == id && loop.Active);

    private Task<SendReceipt> AdmitComposerAsync(string id, JsonObjectPayload input, OpenAiChatConfiguration selected,
        DraftConsumption draft, CancellationToken token, VoiceAdmission? voice) =>
        admission.SendChatInputAsync(id, input, selected, draft, token, voice);

    private Task<SendReceipt> AdmitFiloAsync(string id, JsonObjectPayload input, OpenAiChatConfiguration selected,
        CancellationToken token, RemoteInputIdentity remote) =>
        admission.SendChatInputAsync(id, input, selected, null, token, remote: remote);

    private string? EnqueueAgentInput(ConversationRuntime session, OpenAiChatConfiguration selected,
        JsonObjectPayload input, string? child, string? result) =>
        admission.EnqueueAgentInput(session, selected, input, child, result);

    public async Task<DurableGraphSnapshot?> OpenAsync(string conversationId, CancellationToken token = default)
    {
        await Host.RecoverOpenedFamilyAsync(conversationId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var graph = Store.ReadSnapshot(conversationId);
        if (SqliteConversationStore.AgentParent(graph?.Conversation) is { } parent)
            Host.OpenConversation(conversationId).OnSettled = _ => agents.QueueAgentDelivery(parent);
        return graph;
    }

    public Task<ExecutionRun?> SendAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        string? parentMessageId = null, CancellationToken token = default) =>
        admission.SendAsync(conversationId, text, configuration, parentMessageId, token);
    public Task<SendReceipt> SendOrQueueAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        CancellationToken token = default) =>
        admission.SendOrQueueAsync(conversationId, text, configuration, token);
    public Task<SendReceipt> SendInputOrQueueAsync(string conversationId, JsonObjectPayload input, OpenAiChatConfiguration configuration,
        CancellationToken token = default) =>
        admission.SendInputOrQueueAsync(conversationId, input, configuration, token);

    public Task<ExecutionRun?> CompactAsync(string conversationId, OpenAiChatConfiguration configuration,
        int retainCount = DesktopContextOptions.DefaultRetainCount, string compactPrompt = CompactDefaults.Prompt,
        bool preserveSystemPrompt = true, CancellationToken token = default, StoredMessage? expectedReplacement = null,
        bool automatic = false) =>
        context.CompactAsync(conversationId, configuration, retainCount, compactPrompt, preserveSystemPrompt, token, expectedReplacement, automatic);
    public Task<bool> DeleteCompactAsync(string conversationId, string messageId, CancellationToken token = default,
        StoredMessage? expected = null) =>
        context.DeleteCompactAsync(conversationId, messageId, token, expected);
    public Task<IReadOnlySet<string>> RetainedContextMessageIdsAsync(string conversationId, OpenAiChatConfiguration configuration, CancellationToken token = default) =>
        context.RetainedContextMessageIdsAsync(conversationId, configuration, token);
    public Task<ContextUsage> EstimateContextAsync(string conversationId, OpenAiChatConfiguration configuration,
        CancellationToken token = default, DurableGraphSnapshot? graph = null) =>
        context.EstimateContextAsync(conversationId, configuration, token, graph);
    public ContextUsage EmptyContextUsage() => context.EmptyContextUsage();
    public OpenAiChatConfiguration CompactConfiguration(OpenAiChatConfiguration conversation, string? model, bool preserve) =>
        context.CompactConfiguration(conversation, model, preserve);

    public static IReadOnlyList<StoredMessage> SelectedMessages(DurableGraphSnapshot graph) => ChatPath.SelectBranch(graph);

    // Drawer search is a local user action, independent of permission to expose history to a model.
    public IReadOnlyList<HistoryHit> SearchDrawerMessages(string query, CancellationToken token) =>
        ConversationHistoryTools.HistoryHits(Store, query.Trim(), 20, new(), token);

    public DesktopThinkingOptions ReadChatThinking(string id) => controls.ReadChatThinking(id);
    public bool ChatSwitch(string id, string key) => controls.ChatSwitch(id, key);
    public Task SetChatSwitchAsync(string id, string key, bool enabled) => controls.SetChatSwitchAsync(id, key, enabled);
    public Task SetChatLevelAsync(string id, string key, string level) => controls.SetChatLevelAsync(id, key, level);
    public Task SetChatToolGroupAsync(string id, string group, bool enabled) => controls.SetChatToolGroupAsync(id, group, enabled);

    public ChatToolGroup[] ChatTools(string id, OpenAiChatConfiguration config) => catalog.ChatTools(id, config);
    internal AgentToolRegistry BuildTools(string conversationId, OpenAiChatConfiguration configuration,
        bool automation, IReadOnlySet<string>? denied = null) =>
        catalog.BuildTools(conversationId, configuration, automation, denied);

    public const string DefaultTitlePrompt = ChatTitlePreferences.DefaultTitlePrompt;
    public bool AutoGenerateTitle => titlePreferences.AutoGenerateTitle;
    public bool TitleNotifications => titlePreferences.TitleNotifications;
    public string? TitleModel => titlePreferences.TitleModel;
    public string TitlePrompt => titlePreferences.TitlePrompt;
    public Task<bool> ToggleChatPinAsync(string id, bool expected) =>
        Host.OpenConversation(id).InvokeAsync(() => Store.TryTogglePin(id, expected, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private ChatTitleService? titles;
    private ChatTitleService Titles => LazyInitializer.EnsureInitialized(ref titles,
        () => new ChatTitleService(Host, Store, () => AutoGenerateTitle, titlePreferences.SelectTitleModel, MeteredClient));

    internal static string InitialTitle(string text) => ChatTitleService.InitialTitle(text);

    public Task<bool> RenameChatAsync(StoredConversation conversation, string title, CancellationToken token = default,
        bool manual = true) => Titles.RenameChatAsync(conversation, title, token, manual);

    public Task<bool> GenerateChatTitleAsync(string id, CancellationToken token, bool automatic = false) =>
        Titles.GenerateChatTitleAsync(id, token, automatic);

    public static bool IsVisibleMessage(StoredMessage row) => DisplayMessages.IsVisibleMessage(row);
    internal static bool HasRoundReferences(StoredMessage row) => DisplayMessages.HasRoundReferences(row);

    public static StoredMessage ResolveDisplayMessage(DurableGraphSnapshot graph, StoredMessage row) =>
        DisplayMessages.ResolveDisplayMessage(graph, row);

    internal static string FormatShareText(string title, IEnumerable<StoredMessage> rows) =>
        ConversationShare.FormatShareText(title, rows);

    public string ShareConversation(string conversationId, string? assistantMessageId = null) =>
        ConversationShare.ShareConversation(Store.ReadSnapshot(conversationId)
            ?? throw new InvalidOperationException("Conversation is missing."), assistantMessageId);

    public UsageLedger Usage { get; }
    internal OpenAiChatClient MeteredClient() => new(http)
    {
        RecordUsage = (model, data) => Usage.Record(UsageStats.FromResponse(model, data, DateTimeOffset.UtcNow))
    };

    public event Action<string>? ComposerDraftChanged;

    private void NotifyDraft(string owner)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(ComposerDraftChanged))
        {
            try { observer(owner); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Draft observer failed ({0})", error.GetType().Name);
            }
        }
    }

    public void ConfigureImagePreparer(Func<string, string, CancellationToken, Task<PreparedDraftImage>> prepare) =>
        composer.ConfigureImagePreparer(prepare);
    public ComposerDraft ReadComposerDraft(string owner) => composer.ReadComposerDraft(owner);
    public void MoveComposerDraft(string source, string destination) => composer.MoveComposerDraft(source, destination);
    public ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default) =>
        composer.ChooseNewChatSync(owner, pair, epoch, token);
    public ComposerDraft WriteComposerText(string owner, string text) => composer.WriteComposerText(owner, text);
    public ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null,
        CancellationToken token = default) =>
        composer.TryWriteComposerText(owner, text, epoch, initialPair, token);
    public Task AddComposerImagesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        composer.AddComposerImagesAsync(owner, sources, token);
    public Task AddComposerFilesAsync(string owner, IEnumerable<string> sources, CancellationToken token = default) =>
        composer.AddComposerFilesAsync(owner, sources, token);
    public Task AddComposerImageAsync(string owner, string fileName, Stream content, CancellationToken token = default) =>
        composer.AddComposerImageAsync(owner, fileName, content, token);
    public ComposerDraft OpenComposerDraft(string owner) => composer.OpenComposerDraft(owner);
    public FrozenComposerInput FreezeComposerInput(string owner) => composer.FreezeComposerInput(owner);
    public Task<SendReceipt> SendComposerInputAsync(FrozenComposerInput frozen, string conversationId, OpenAiChatConfiguration configuration,
        CancellationToken token = default, Action? submitting = null, VoiceTurnInput? voice = null) =>
        composer.SendComposerInputAsync(frozen, conversationId, configuration, token, submitting, voice);
    public Task<PreparedDraftImage> PrepareDraftImageAsync(string source, string directory, CancellationToken token) =>
        composer.PrepareDraftImageAsync(source, directory, token);
    public void RetryComposerImage(string owner, string id) => composer.RetryComposerImage(owner, id);
    public void RemoveComposerImage(string owner, string id) => composer.RemoveComposerImage(owner, id);
    public void SelectComposerPdfPages(string owner, string id, IReadOnlyList<int> pages) =>
        composer.SelectComposerPdfPages(owner, id, pages);
    public Task SelectComposerVideoFramesAsync(string owner, string id, int frameCount, long intervalMs, CancellationToken token = default) =>
        composer.SelectComposerVideoFramesAsync(owner, id, frameCount, intervalMs, token);

    // The selector needs the same filtered and ordered choices as chat, without
    // exposing the selected provider's authenticated configuration to settings.
    IReadOnlyList<ChatModelChoice> IChatModelChoices.ReadChoices() => ReadChatModels(null).Choices;

    private GenerationPreferences Preferences => new(Settings, ReadSwitch);

    public void SaveCompactDialog(string prompt, int retainCount, bool preserve, string? model) =>
        Preferences.SaveCompactDialog(prompt, retainCount, preserve, model);
    public DesktopContextOptions ReadContextOptions() => Preferences.ReadContextOptions();
    public void ConfigureContext(DesktopContextOptions options) => Preferences.ConfigureContext(options);
    public DesktopThinkingOptions ReadThinkingOptions() => Preferences.ReadThinkingOptions();
    public void ConfigureThinking(DesktopThinkingOptions options) => Preferences.ConfigureThinking(options);
    public bool AttachmentAsFile(string type) => Preferences.AttachmentAsFile(type);
    public void ConfigureAttachmentAsFile(string type, bool asFile) => Preferences.ConfigureAttachmentAsFile(type, asFile);
    public int? ModelContextOverride(DesktopModelReference model) => Preferences.ModelContextOverride(model);
    public GenerationParameters ReadGenerationDefaults(DesktopModelReference? model = null) =>
        Preferences.ReadGenerationDefaults(model);
    public void ConfigureGenerationDefault(string field, double? value) => Preferences.ConfigureGenerationDefault(field, value);

    public GenerationParameters ReadGenerationParameters(string conversationId) =>
        controls.GenerationDrafts.ReadGenerationParameters(conversationId);
    public GenerationParameterEdit EditGenerationParameters(string id, DesktopModelReference? model) =>
        controls.GenerationDrafts.EditGenerationParameters(id, model);
    public Task SetGenerationParametersAsync(string conversationId, GenerationParameters parameters, CancellationToken token = default) =>
        controls.GenerationDrafts.SetGenerationParametersAsync(conversationId, parameters, token);

    public int EffectiveContextWindow(string? conversationId, OpenAiChatConfiguration? configuration = null) =>
        projection.EffectiveContextWindow(conversationId, configuration);

    private SystemPromptCatalog Prompts => new(Settings);
    public IReadOnlyList<SystemPromptChoice> ReadSystemPrompts() => Prompts.ReadSystemPrompts();
    public JsonObjectPayload ReadSystemPromptDefinition(string id) => Prompts.ReadSystemPromptDefinition(id);
    public void InitializeDefaultSystemPrompt() => Prompts.InitializeDefaultSystemPrompt();
    public void SetDefaultSystemPrompt(string id) => Prompts.SetDefaultSystemPrompt(id);
    public void SaveSystemPromptDefinition(JsonObjectPayload definition, JsonObjectPayload? expected = null) =>
        Prompts.SaveSystemPromptDefinition(definition, expected);
    public void DeleteSystemPrompt(string id, JsonObjectPayload expected) => Prompts.DeleteSystemPrompt(id, expected);

    public static JsonObjectPayload CreateSystemPromptDraft(JsonObjectPayload? source = null, bool duplicate = false,
        bool builtIn = false, string? language = null) =>
        SystemPromptCatalog.CreateSystemPromptDraft(source, duplicate, builtIn, language);

    public string? ReadConversationSystemPromptId(string conversationId) =>
        controls.ReadConversationSystemPromptId(conversationId);
    public Task SetConversationSystemPromptAsync(string conversationId, string? promptId, CancellationToken token = default) =>
        controls.SetConversationSystemPromptAsync(conversationId, promptId, token);

    internal HashSet<string> BlockedPrompts
    {
        get => library.BlockedPrompts;
        set => library.BlockedPrompts = value;
    }

    internal Sync.LibraryGrants? InstructionGrants
    {
        get => library.InstructionGrants;
        set => library.InstructionGrants = value;
    }

    public InstructionFileStore Memories => library.Memories;
    public InstructionFileStore Skills => library.Skills;
    public InstructionFileStore ActiveMemory => library.ActiveMemory;
    public bool SkillReadEnabled => library.SkillReadEnabled;
    public bool SkillModifyPreference => library.SkillModifyPreference;
    public bool SkillModifyEnabled => library.SkillModifyEnabled;
    public AskUserController Questions { get; } = new();
    public bool ReplayReasoning => policy.ReplayReasoning;

    public static IReadOnlyList<string> WebProviders => WebSearchConfiguration.WebProviders;
    public static string WebProviderName(string provider) => WebSearchConfiguration.WebProviderName(provider);
    public bool WebSearchEnabled => controls.WebSearchEnabled;
    public int WebSearchLimit => policy.WebSearchLimit;
    private WebSearchConfiguration? searchConfiguration;
    public WebSearchConfiguration SearchConfiguration => LazyInitializer.EnsureInitialized(ref searchConfiguration,
        () => new WebSearchConfiguration(Settings, providerState.Keys.Vault is ISystemProviderKeyVault));

    public string WebSearchProvider => SearchConfiguration.WebSearchProvider;
    public string WebSearchBaseUrl => SearchConfiguration.WebSearchBaseUrl;
    public string ReadWebKey(string provider) => SearchConfiguration.ReadWebKey(provider);
    public void SaveWebKey(string provider, string secret) => SearchConfiguration.SaveWebKey(provider, secret);

    public const string DefaultTranscriptionPrompt = ImageTools.DefaultTranscriptionPrompt;
    public IReadOnlyList<DesktopModelReference> ImageGenerationModels() => imageTools.ImageGenerationModels();

    public bool AccessPastConversations => policy.AccessPastConversations;
    public int SearchMatchLimit => policy.SearchMatchLimit;
    public int SearchContextWindow => policy.SearchContextWindow;
    public static IReadOnlyList<int> QuestionTimeouts => ChatToolPolicy.QuestionTimeouts;
    public int QuestionTimeoutMinutes => policy.QuestionTimeoutMinutes;
    public bool PlanAfterCompact => policy.PlanAfterCompact;
    public bool TodoEnabled => policy.TodoEnabled;
    public bool GoalEnabled => policy.GoalEnabled;
    public static ConversationPlan ReadPlan(StoredConversation? chat) => ConversationPlanTools.ReadPlan(chat);

    internal static string? StreamingMcpId(string args) => McpToolDiscovery.StreamingMcpId(args);
    public (string Target, string Name)? McpPresentation(string arguments) =>
        McpToolDiscovery.Presentation(McpServers, arguments);

    public McpServerCatalog McpServers { get; }
    public IReadOnlyList<McpServerConfiguration> McpConfigurations => McpServers.Configurations;
    public bool McpToolsEnabled => McpServers.Enabled;
    public Task SetMcpToolsEnabledAsync(bool enabled) => McpServers.SetEnabledAsync(enabled);
    public Task SaveMcpAsync(McpServerConfiguration configuration, CancellationToken token = default) =>
        McpServers.SaveAsync(configuration, token);
    public Task RemoveMcpAsync(string id, CancellationToken token = default) => McpServers.RemoveAsync(id, token);
    public Task RefreshMcpServerAsync(string id, CancellationToken token = default) => McpServers.RefreshAsync(id, token);
    public Task RefreshMcpAsync(CancellationToken token = default) => McpServers.RefreshAllAsync(token);

    public event Action<string>? AgentActivityChanged
    {
        add => Host.AgentSlots!.Changed += value;
        remove => Host.AgentSlots!.Changed -= value;
    }

    public IReadOnlySet<string> ReadGeneratingConversations() => agents.ReadGeneratingConversations();

    public Task DeleteConversationTreeAsync(StoredConversation expected) =>
        DeleteTreeAsync(expected, null);

    private ConversationTreeDeletion TreeDeletion => new(Host, Store, Automation, StopLoop, controls.ForgetDraft);

    internal Task DeleteTreeAsync(StoredConversation expected, BranchDeletion? branch) =>
        TreeDeletion.DeleteTreeAsync(expected, branch);

    AgentLimitSettings IAgentSettings.Limits => new(Settings, Host.AgentSlots!);
    public void SetAgentLimits(int total, int concurrent) => ((IAgentSettings)this).Limits.Set(total, concurrent);

    public bool SubagentsEnabled => agents.Policy.SubagentsEnabled;
    public bool SubagentDeletionEnabled => agents.Policy.SubagentDeletionEnabled;
    public int SubagentTotal => agents.Policy.SubagentTotal;
    public int SubagentConcurrent => agents.Policy.SubagentConcurrent;
    public bool GroupSubagents => agents.Policy.GroupSubagents;
    public string? RecommendedAgentModel => agents.Policy.RecommendedAgentModel;
    public string[] AgentModels() => agents.Policy.AgentModels();

    public static SubagentSummary[] AgentSummaries(string parent, IEnumerable<StoredConversation> conversations,
        IReadOnlySet<string> running) => SubagentResults.AgentSummaries(parent, conversations, running);

    // Android WebUiSubagents.forwardSubagents: a child conversation lists its siblings under the
    // parent it belongs to, and a top-level conversation lists its own children.
    internal static (string? Parent, string Owner) SubagentScope(StoredConversation conversation) =>
        SqliteConversationStore.AgentParent(conversation) is { } parent ? (parent, parent) : (null, conversation.Id);

    public bool LocalShellEnabled => policy.LocalShellEnabled;
    public ShellDeviceCatalog ShellDevices { get; }
    public IReadOnlyList<ConchServerConfiguration> ConchConfigurations =>
        ShellDevices.Read().Select(entry => entry.Conch).OfType<ConchServerConfiguration>().ToArray();
    public bool HasConchSession(string id) => ShellDevices.Read().Any(entry => entry.Conch?.Id == id && entry.Configured);
    public void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null, bool replaceProtocol = false) =>
        ShellDevices.SaveConch(configuration, sessionKey, replaceProtocol);
    public void RemoveConch(string id) => ShellDevices.Remove(false, id);

    public IReadOnlyList<SshServerConfiguration> SshConfigurations =>
        ShellDevices.Read().Select(entry => entry.Ssh).OfType<SshServerConfiguration>().ToArray();
    public bool HasSshSession(string id) => ShellDevices.HasSshSession(id);
    public bool UsesSshPrivateKey(string id) => ShellDevices.Read().Any(entry => entry.Ssh?.Id == id && entry.UsesPrivateKey);
    public void SaveSsh(SshServerConfiguration server, string? password = null, string? privateKey = null, string? passphrase = null,
        bool replaceProtocol = false) => ShellDevices.SaveSsh(server, password, privateKey, passphrase, replaceProtocol);
    public void RemoveSsh(string id) => ShellDevices.Remove(true, id);

    public static Task<string> ProbeSshFingerprintAsync(string host, int port, CancellationToken token) =>
        ShellDeviceCatalog.ProbeSshFingerprintAsync(host, port, token);

    public bool IsVoiceCall(string conversationId) => library.IsVoiceCall(conversationId);
    // Completion can wait on both the UI dispatcher and a storage lookup.
    public bool ShouldNotifyCompletion(string id, bool task, bool completed, bool inCallAtCompletion) =>
        !inCallAtCompletion && !IsVoiceCall(id) && (task ? NotifyTasks : completed && NotifyReplies);

    public void SetVoiceCall(string? conversationId, string? cut = null) => library.SetVoiceCall(conversationId, cut);
    public VoicePreferences ReadVoice(bool output) => voiceProfiles.ReadVoice(output);
    public VoiceCallPreferences ReadVoiceCall() => voiceProfiles.ReadVoiceCall();
    public void SelectVoice(bool output, string id) => voiceProfiles.SelectVoice(output, id);
    public bool HasVoiceKey(bool output, VoiceProfile profile) => voiceProfiles.HasVoiceKey(output, profile);
    public void SaveVoice(bool output, VoiceProfile profile, string? credential) => voiceProfiles.SaveVoice(output, profile, credential);
    public void DeleteVoice(bool output, string id) => voiceProfiles.DeleteVoice(output, id);
    SettingsDeletion IVoiceProfiles.PrepareDeletion(bool output, VoiceProfile expected) => voiceProfiles.PrepareDeletion(output, expected);
    IVoiceEdit IVoiceProfiles.BeginEdit(bool output, VoiceProfile original, bool create) =>
        voiceProfiles.BeginEdit(output, original, create);
    public Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null) =>
        voiceProfiles.TranscribeSpeechAsync(profile, wav, token, previewKey);
    public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
        voiceProfiles.SynthesizeSpeechAsync(profile, text, token, previewKey);

    internal IRecordProtection LocalProtection =>
        ExecutionPlatform.Current.Protection(providerState.Keys.Vault is ISystemProviderKeyVault);

    IProviderAccountStatus? IProviderAccounts.GetAccount(string providerName) => GetAccount(providerName);
    IProviderModelSync? IProviderAccounts.CaptureAccountSync(string name, OAuthAccountState expected) =>
        modelCatalog.Sync.CaptureAccountSync(name, expected);
    IModelSelection IModelSettings.ReadSelection() => modelCatalog.ReadSelection();
    IProviderConnectionEdit? IProviderCatalogEditor.BeginConnectionEdit(DesktopProviderInfo? source, DesktopProviderOption? builtIn) =>
        connections.BeginConnectionEdit(source, builtIn);
    SettingsDeletion IProviderCatalogEditor.PrepareDeletion(DesktopProviderInfo expected) => connections.PrepareDeletion(expected);

    public event Action<string, OAuthAccountState>? AccountStateChanged
    {
        add => providerState.Accounts.AccountStateChanged += value;
        remove => providerState.Accounts.AccountStateChanged -= value;
    }

    public OpenAiChatConfiguration? ActiveConfiguration => providerState.ActiveConfiguration;
    public void RefreshProviderBindings() => providerState.RefreshProviderBindings();
    internal void SetAccountsForTest(ChatGptAccount? chatGpt = null, DeepSeekAccount? deepSeek = null, OpenCodeAccount? openCode = null) =>
        providerState.Accounts.SetAccountsForTest(chatGpt, deepSeek, openCode);
    public IOAuthAccount? GetAccount(string providerName) => providerState.Accounts.GetAccount(providerName);
    public void EnsureBuiltInProviderListed(string providerName) => connections.EnsureBuiltInProviderListed(providerName);
    public void StartAccountSignIn(string providerName) => providerState.Accounts.StartAccountSignIn(
        providerName, EnsureBuiltInProviderListed, name => GetProvider(name)?.IsAccountProvider == true);
    public void StartAccountSignOut(string providerName) => providerState.Accounts.StartAccountSignOut(providerName);
    public void CancelAccountAction(string providerName) => providerState.Accounts.CancelAccountAction(providerName);

    public IReadOnlyList<DesktopProviderPreset> ReadProviderPresets() => connections.ReadProviderPresets();
    public IReadOnlyList<DesktopProviderOption> ReadBuiltInProviderOptions() => connections.ReadBuiltInProviderOptions();
    public IReadOnlyList<DesktopProviderInfo> ReadProviders() => connections.ReadProviders();
    public DesktopProviderInfo? GetProvider(string name) => connections.GetProvider(name);
    public ProviderAvailability ProviderStatus(DesktopProviderInfo provider) => connections.ProviderStatus(provider);
    public void SaveProvider(DesktopProviderInfo provider) => connections.SaveProvider(provider);
    public void SaveProviderDraft(string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId) =>
        connections.SaveProviderDraft(previous, provider, keys, activeId);
    public void RenameProvider(string oldName, string newName) => connections.RenameProvider(oldName, newName);
    public void DeleteProvider(string name) => connections.DeleteProvider(name);
    public void ReorderProviders(IReadOnlyList<string> order) => connections.ReorderProviders(order);
    public void SetProviderModels(string name, IReadOnlyList<string> models) => connections.SetProviderModels(name, models);

    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name) =>
        providerState.ReadProviderKeyState(name);
    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;
    public string? GetProviderKey(string name) => providerState.GetProviderKey(name);
    public void SetProviderKey(string name, string? key) => connections.SetProviderKey(name, key);
    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId) =>
        connections.CommitProviderKeys(name, keys, activeId);

    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, HttpClient client,
        CancellationToken cancellationToken = default) => modelCatalog.Sync.SyncProviderModelsAsync(name, client, cancellationToken);
    public Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default) =>
        modelCatalog.Sync.SyncProviderModelsAsync(name, cancellationToken);
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetchedModels() => modelCatalog.Sync.ReadFetchedModels();
    public void SetFetchedModels(string provider, IReadOnlyList<string> models) => modelCatalog.Sync.SetFetchedModels(provider, models);
    public IReadOnlyList<DesktopModelReference> ReadEnabledModels() => modelCatalog.ReadEnabledModels();
    public void SetEnabledModels(IReadOnlyList<DesktopModelReference> references) => modelCatalog.SetEnabledModels(references);
    public DesktopModelNames ReadModelNames() => modelCatalog.ReadModelNames();
    public IReadOnlyDictionary<string, string> ReadModelAliases() => modelCatalog.ReadModelAliases();
    public bool? ModelProviderNameOverride(DesktopModelReference model) => modelCatalog.ModelProviderNameOverride(model);
    public void SetModelAlias(DesktopModelReference model, string? alias, bool? showProviderName = null, ModelContextEdit? context = null) =>
        modelCatalog.SetModelAlias(model, alias, showProviderName, context);
    public void SaveCustomModel(DesktopModelReference? original, DesktopModelReference? model,
        string? alias = null, bool? showProviderName = null, ModelContextEdit? context = null) =>
        modelCatalog.SaveCustomModel(original, model, alias, showProviderName, context);
    public void SelectProviderModel(DesktopModelReference reference) => modelCatalog.ReadSelection().SelectDefault(reference);
    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false) => modelCatalog.ReadChatModels(modelId, webSelector);
    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        chatModels.SelectConversationModelAsync(conversation, model);

    public bool AutomationToolsEnabled => policy.AutomationToolsEnabled;

    string? ITaskWorkspace.ActivePromptId => Settings.ReadActivePromptId();

    bool ITaskWorkspace.CanRunTask(string model) =>
        ReadChatModels(model).Configuration is { } config && (model.Length == 0 || config.Model == model);

    Task<IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>> ITaskWorkspace.ReadTaskPreviewsAsync(
        AutomationHistory[] history) => Task.Run(() => Store.ReadTaskPreviews(history.Select(entry => entry.ConversationId)));

    public AutomationStore Automation { get; }

    public string? TaskSource(StoredConversation chat) => automation.Catalog.TaskSource(chat);
    internal bool IsChat(StoredConversation chat) => automation.Catalog.IsChat(chat);
    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null) =>
        automation.Catalog.ReadRemoteSessions(token, page, ids);

    public IReadOnlyList<StoredConversation> ReadChatCatalog(bool creationOrder = false, bool requireContent = false,
        int? limit = null) => automation.Catalog.ReadChatCatalog(creationOrder, requireContent, limit);

    public string? AutomationError => automation.Scheduler.AutomationError;
    public event Action<AutomationFailure>? AutomationFailed
    {
        add => automation.Scheduler.AutomationFailed += value;
        remove => automation.Scheduler.AutomationFailed -= value;
    }

    internal Task TickAutomationAsync() => automation.Scheduler.TickAutomationAsync();

    public void RegisterAutomationProvider(OpenAiChatConfiguration configuration) =>
        automation.RegisterAutomationProvider(configuration);

    public event Action<string>? LoopChanged
    {
        add => automation.LoopChanged += value;
        remove => automation.LoopChanged -= value;
    }

    public ConversationLoop StartLoop(string conversationId, int intervalSeconds, int maxCycles = 10, string? prompt = null) =>
        automation.StartLoop(conversationId, intervalSeconds, maxCycles, prompt);
    public void StopLoop(string conversationId) => automation.StopLoop(conversationId);

    public Task<string?> RunTaskNowAsync(string taskId) => automation.RunTaskNowAsync(taskId);
    public Task<string?> RunTaskNowAsync(ScheduledAgentTask task) => automation.RunTaskNowAsync(task);

    internal DesktopBackupScheduler Backups { get; }
    public IBackupSettings BackupSettings => Backups;
    public DesktopBackupResult? LastBackupResult => Backups.LastBackupResult;
    public DesktopBackupOptions ReadBackupOptions() => Backups.ReadBackupOptions();
    public void ConfigureBackup(DesktopBackupOptions options) => Backups.ConfigureBackup(options);
    public Task<DesktopBackupResult> CheckBackupAsync(CancellationToken token = default) => Backups.CheckBackupAsync(token);

    private ArchiveTransfer? archiveTransfer;
    private ArchiveTransfer Archives => LazyInitializer.EnsureInitialized(ref archiveTransfer, () =>
        new ArchiveTransfer(Paths, Settings, Store, Automation,
            new(Memories, Skills, ActiveMemory, () => InstructionGrants),
            new(Host, providerState.Gate, () => automation.Scheduler.HasRuns)));

    public Task<NativeArchiveResult> ExportConversationsAsync(string destination, CancellationToken token = default) =>
        ExportArchiveAsync(destination, new(true, false, false), token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection,
        CancellationToken token = default) => Archives.ExportArchiveAsync(destination, selection, token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection, string? baselinePath,
        CancellationToken token = default) => Archives.ExportArchiveAsync(destination, selection, baselinePath, token);

    public NativeArchivePreview PreviewArchive(NativeArchive archive, CancellationToken token = default) =>
        Archives.PreviewArchive(archive, token);

    public Task<NativeArchiveResult> ImportConversationsAsync(NativeArchive archive, bool replace, CancellationToken token = default) =>
        ImportArchiveAsync(archive, new(replace ? NativeImportStrategy.Replace : NativeImportStrategy.Merge), token);

    public Task<NativeArchiveResult> ImportArchiveAsync(NativeArchive archive, NativeImportSelection selection,
        CancellationToken token = default) => Archives.ImportArchiveAsync(archive, selection, token);

    public static IReadOnlyList<string> AppearancePresets => DesktopAppearanceOptions.AppearancePresets;
    public static IReadOnlyList<string> AppearanceStyles => DesktopAppearanceOptions.AppearanceStyles;
    public DesktopAppearanceOptions ReadAppearanceOptions() => DesktopAppearanceOptions.Read(Settings.Read().Element);

    internal event Action? AppearanceChanged;

    public void ConfigureAppearance(DesktopAppearanceOptions value)
    {
        DesktopAppearanceOptions.Apply(Settings, null, value);
        AppearanceChanged?.Invoke();
    }

    bool IAppearanceSettings.TryConfigure(DesktopAppearanceOptions displayed, DesktopAppearanceOptions next)
    {
        ArgumentNullException.ThrowIfNull(displayed);
        if (displayed == next) return true;
        if (!DesktopAppearanceOptions.Apply(Settings, displayed, next)) return false;
        AppearanceChanged?.Invoke();
        return true;
    }

    private ProxyConfiguration? proxyConfiguration;
    public ProxyConfiguration NetworkProxy => LazyInitializer.EnsureInitialized(ref proxyConfiguration,
        () => new ProxyConfiguration(Settings, providerState.Keys.Vault is ISystemProviderKeyVault));

    public DesktopProxySettings ReadProxySettings() => NetworkProxy.ReadProxySettings();
    public void ConfigureProxy(DesktopProxySettings proxy) => NetworkProxy.ConfigureProxy(proxy);
    public string ReadProxyPassword(DesktopProxySettings proxy) => NetworkProxy.ReadProxyPassword(proxy);
    public void SaveProxyPassword(DesktopProxySettings proxy, string password) => NetworkProxy.SaveProxyPassword(proxy, password);

    internal HttpClient CreateNetworkClient(bool web = false, bool publicOnly = false) =>
        new(new ProxyHttpHandler(NetworkProxy.Route, web, publicOnly)) { Timeout = Timeout.InfiniteTimeSpan };

    public const int RatingPromptMessages = RatingService.RatingPromptMessages;
    public const int RatingPromptDays = RatingService.RatingPromptDays;
    private RatingService Feedback => new(Settings, http);
    private ReleaseChecker? releaseChecker;
    private ReleaseChecker Releases => LazyInitializer.EnsureInitialized(ref releaseChecker, () => new ReleaseChecker(Settings, http));

    public bool DesktopAutoUpdate => Releases.DesktopAutoUpdate;
    internal static int CompareVersions(string a, string b) => ReleaseChecker.CompareVersions(a, b);
    public Task<DesktopUpdateInfo?> CheckDesktopUpdateAsync(string currentVersion, CancellationToken token = default) =>
        Releases.CheckDesktopUpdateAsync(currentVersion, token);
    public Task<DesktopUpdateInfo?> CheckDesktopUpdateIfDueAsync(string currentVersion, CancellationToken token = default) =>
        Releases.CheckDesktopUpdateIfDueAsync(currentVersion, token);

    public bool CheckRatingPrompt(long now) => Feedback.CheckRatingPrompt(now);
    public void MarkRatingPromptSubmitted() => Feedback.MarkRatingPromptSubmitted();
    public void MarkRatingPromptDismissed() => Feedback.MarkRatingPromptDismissed();
    public void IncrementMessagesSent() => Feedback.IncrementMessagesSent();
    public int TotalMessagesSent() => Feedback.TotalMessagesSent();
    public bool ClaimSubmissionMessage(string id) => Feedback.ClaimSubmissionMessage(id);

    public Task<SubmissionResponse> SubmitRatingAsync(int rating, string app, string appVersion, long versionCode,
        string? name = null, string? email = null, string? comment = null, CancellationToken token = default) =>
        Feedback.SubmitRatingAsync(rating, app, appVersion, versionCode, name, email, comment, token);

    public Task<SubmissionResponse> SubmitCrashReportAsync(DesktopCrashReporter reporter, string reportJson,
        string packageName, CancellationToken token = default) =>
        Feedback.SubmitCrashReportAsync(reporter, reportJson, packageName, token);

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
        var accounts = providerState.Accounts.CloseAsync();
        var credentials = providerState.Keys.CloseAsync();
        var imports = Imports.CloseAsync();
        await Drain(() => remote).ConfigureAwait(false);
        await Drain(async () => await MarkdownMedia.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Drain(() => accounts).ConfigureAwait(false);
        await Drain(() => credentials).ConfigureAwait(false);
        await Drain(Backups.StopAsync).ConfigureAwait(false);
        await Drain(() => imports).ConfigureAwait(false);
        await Drain(automation.Scheduler.StopAutomationPumpAsync).ConfigureAwait(false);
        await Drain(async () => await Host.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        await Drain(automation.Scheduler.AwaitAutomationAsync).ConfigureAwait(false);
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
