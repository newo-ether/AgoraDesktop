using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime;
using Agora.Runtime.Sync;
using static Agora.Storage.ConversationRows;

namespace Agora.Storage;

internal enum SelectionKind { Run, Message }

// Public profile lifetime and stable API. Each operation has one typed owner.
// No collaborator receives the store or can resolve arbitrary services through it.
public sealed class SqliteConversationStore : IDisposable, IComposerStore, IRemoteDraftSources, IConversationHistory,
    IChatPresentationStore, IAutomationCatalogStore, ICompactStore, IConversationSettings,
    ISharedChatCatalog, IAnswerMedia
{
    private readonly ConversationWriter session;
    private readonly ConversationCatalog catalog;
    private readonly DraftTransactions drafts;
    private readonly MediaRetention retention;
    private readonly ConversationDeletion deletion;
    private readonly ArchiveTransactions archives;
    private readonly AutomationTransactions automation;
    private readonly AdmissionTransactions admission;
    private readonly AgentTransactions agents;
    private readonly CheckpointTransactions checkpoints;
    private readonly BranchTransactions branches;
    private readonly ConversationEdits edits;
    private readonly SyncLifecycle lifecycle;
    private readonly SyncStateQueries queries;
    private readonly SyncSharing sharing;
    private readonly SyncImports imports;
    public ConversationRecovery Recovery { get; }

    public SqliteConversationStore(string databasePath) : this(databasePath, TimeProvider.System) { }

    public SqliteConversationStore(string databasePath, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("Database path must be absolute.", nameof(databasePath));
        session = new(ConversationSchema.Open(databasePath));
        Recovery = new(session.Gate, session.Connection, session.PublishConversationChange);
        var metadata = new SyncMetadataRows(clock);
        drafts = new(session, metadata);
        retention = new(session, drafts);
        deletion = new(session, drafts, retention);
        catalog = new(session);
        archives = new(session, catalog);
        automation = new(session, deletion);
        admission = new(session, drafts);
        agents = new(session);
        checkpoints = new(session);
        branches = new(session, deletion, retention, metadata);
        edits = new(session, metadata);

        var capture = new SyncCapture(session, retention.MediaDirectory);
        lifecycle = new(session, deletion, retention, metadata, new SyncTreeCopies(metadata, retention.MediaDirectory));
        queries = new(session, metadata, lifecycle);
        sharing = new(session, metadata, lifecycle, deletion, capture);
        imports = new(session, metadata, capture, queries);
    }

    public event Action<string>? Changed
    {
        add => session.Changed += value;
        remove => session.Changed -= value;
    }

    public event Action? NewChatPolicyChanged
    {
        add => drafts.NewChatPolicyChanged += value;
        remove => drafts.NewChatPolicyChanged -= value;
    }

    public IReadOnlyList<ConversationFootprint> ReadFootprints() => ReadFootprints(out _, CancellationToken.None);

    public IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token) =>
        new ConversationFootprintReader(session.Connection.DataSource, retention.MediaDirectory).Read(out mediaBytes, token);

    public IReadOnlyList<HistoryHit> SearchHistory(string query, int limit, HistoryFilter filter,
        Func<string, bool> citationMatches, CancellationToken token) =>
        new ConversationHistoryReader(session.Connection.DataSource).SearchHistory(query, limit, filter, citationMatches, token);

    public HistoryBranch? ReadSelectedHistory(string conversation, string? owner, CancellationToken token,
        Func<IReadOnlyList<string>, IEnumerable<string>> page) =>
        new ConversationHistoryReader(session.Connection.DataSource).ReadSelectedHistory(conversation, owner, token, page);

    public IEnumerable<SelectedTextRow> ReadSelectedText(string? conversation, CancellationToken token) =>
        new SelectedTextReader(session.Connection.DataSource).ReadSelectedText(conversation, token);

    public DurableGraphSnapshot? ReadSnapshot(string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            var conversation = ReadConversation(transaction, conversationId);
            if (conversation is null) return null;
            var runs = ReadRuns(transaction, conversationId);
            var messages = ReadMessages(transaction, conversationId);
            var snapshot = new DurableGraphSnapshot(conversation, runs, messages,
                ReadSelections(transaction, SelectionKind.Message, conversationId), ReadSelections(transaction, SelectionKind.Run, conversationId));
            transaction.Commit();
            return snapshot;
        }
    }

    public IReadOnlyList<StoredConversation> ReadConversations(bool creationOrder = false, bool requireContent = false,
        ChatCatalogPage? page = null) => catalog.ReadConversations(creationOrder, requireContent, page);
    public IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)> ReadTaskPreviews(IEnumerable<string> ids) =>
        catalog.ReadTaskPreviews(ids);
    public bool MarkGenerationRead(StoredConversation presented, CancellationToken token = default) =>
        catalog.MarkGenerationRead(presented, token);
    public IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(IReadOnlySet<string> tasks, CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null) =>
        catalog.ReadRemoteSessions(tasks, token, page, ids);

    public long CaptureDraftEpoch(string owner) => drafts.CaptureDraftEpoch(owner);
    public ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null,
        CancellationToken token = default) =>
        drafts.TryWriteComposerText(owner, text, epoch, initialPair, token);
    public ComposerDraft? TryUpdateComposerDraft(string owner, long epoch, Func<ComposerDraft, ComposerDraft> edit, string? initialPair = null) =>
        drafts.TryUpdateComposerDraft(owner, epoch, edit, initialPair);
    public ComposerDraft ReadComposerDraft(string owner) => drafts.ReadComposerDraft(owner);
    public ComposerDraft UpdateComposerDraft(string owner, Func<ComposerDraft,ComposerDraft> edit, string? initialPair = null) =>
        drafts.UpdateComposerDraft(owner, edit, initialPair);
    public void MoveComposerDraft(string source, string destination) =>
        drafts.MoveComposerDraft(source, destination);
    public void ConsumeComposerDraft(DraftConsumption consumption) => drafts.ConsumeComposerDraft(consumption);
    public NewChatPolicy NewChatSync => drafts.NewChatSync;
    public void ConfigureNewChatSync(NewChatPolicy policy) => drafts.ConfigureNewChatSync(policy);
    public static bool IsNewChatDraft(string owner) => DraftTransactions.IsNewChatDraft(owner);
    public ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default) =>
        drafts.ChooseNewChatSync(owner, pair, epoch, token);

    public void SetQueuedMedia(string conversationId, IEnumerable<JsonObjectPayload> inputs, DraftConsumption? admission = null) =>
        retention.SetQueuedMedia(conversationId, inputs, admission);
    public void ReleaseVoiceFrame(string path) => retention.ReleaseVoiceFrame(path);
    public void BeginDraftPreparation(string source) => retention.BeginDraftPreparation(source);
    public void EndDraftPreparation(string source) => retention.EndDraftPreparation(source);
    public void EndRemotePreparation(IReadOnlyList<string> sources) => retention.EndRemotePreparation(sources);

    public bool DeleteConversation(StoredConversation expected) => deletion.DeleteConversation(expected);
    public bool DeleteConversation(StoredConversation expected, bool localOnly) =>
        deletion.DeleteConversation(expected, localOnly);

    public void CaptureArchiveSnapshot(string destination) => archives.CaptureArchiveSnapshot(destination);
    public void StageNativeGraph(NativeArchive archive, CancellationToken token = default) =>
        archives.StageNativeGraph(archive, token);
    internal void StageNativeGraph(NativeArchive archive, CancellationToken token, NativeArchiveMedia? media,
        Func<string?, string?>? resolvePromptId = null) =>
        archives.StageNativeGraph(archive, token, media, resolvePromptId);
    public void ImportNativeSnapshot(string stagingPath, bool replace, CancellationToken token = default) =>
        archives.ImportNativeSnapshot(stagingPath, replace, token);
    internal void ImportNativeSnapshot(string stagingPath, bool replace, CancellationToken token, string? automationState) =>
        archives.ImportNativeSnapshot(stagingPath, replace, token, automationState);
    public void WriteNativeConversation(Utf8JsonWriter writer, string conversationId, CancellationToken token = default) =>
        archives.WriteNativeConversation(writer, conversationId, token);
    internal void WriteNativeConversation(Utf8JsonWriter writer, string conversationId, CancellationToken token, NativeArchiveMedia? media) =>
        archives.WriteNativeConversation(writer, conversationId, token, media);
    public void SetArchivedLoops(IReadOnlyList<JsonElement> loops) => archives.SetArchivedLoops(loops);

    public HashSet<string> LegacyTaskChats() => automation.LegacyTaskChats();
    internal void DeleteTaskHistory(string taskId, HashSet<string> ids, string next) =>
        automation.DeleteTaskHistory(taskId, ids, next);
    internal string? ReadAutomationState() => automation.ReadAutomationState();
    internal string InitializeAutomationState(string payload) => automation.InitializeAutomationState(payload);
    internal void WriteAutomationState(string payload) => automation.WriteAutomationState(payload);

    public DurableGraphSnapshot AdmitGraph(RunEffectIdentity inputIdentity, StoredRun run,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<BranchSelection> messageSelections,
        string? conversationModelId, long at, bool touchConversationOnAdmission,
        StoredConversation? newConversation = null, IReadOnlyList<BranchSelection>? expectedSelections = null,
        DraftConsumption? draftConsumption = null) =>
        admission.AdmitGraph(inputIdentity, run, messages, messageSelections,
            conversationModelId, at, touchConversationOnAdmission, newConversation, expectedSelections, draftConsumption);
    public void CommitAdmission(RunEffectIdentity inputIdentity, StoredRun run,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<BranchSelection> messageSelections,
        string? conversationModelId, long at, bool touchConversationOnAdmission,
        StoredConversation? newConversation, IReadOnlyList<BranchSelection>? expectedSelections,
        DraftConsumption? draftConsumption) =>
        admission.CommitAdmission(inputIdentity, run, messages, messageSelections,
            conversationModelId, at, touchConversationOnAdmission, newConversation, expectedSelections, draftConsumption);
    public StoredRun? FindRun(string conversationId, string runId) => admission.FindRun(conversationId, runId);

    public void RequireAgentOwner(RunEffectIdentity owner) => agents.RequireAgentOwner(owner);
    public StoredConversation? ReadChatHeader(string id) => agents.ReadChatHeader(id);
    public (StoredConversation Chat, StoredMessage? Message)? ReadChatMessage(string id, string? messageId) =>
        agents.ReadChatMessage(id, messageId);
    public bool IsAgent(string id) => agents.IsAgent(id);
    public void SetPlan(RunEffectIdentity owner, bool goal, string? value) => agents.SetPlan(owner, goal, value);
    public StoredConversation[] ReadAgents(string parent) => agents.ReadAgents(parent);
    public void CreateAgent(RunEffectIdentity owner, string id, string title, string model, int limit) =>
        agents.CreateAgent(owner, id, title, model, limit);
    public bool HasPendingAgentResult(string parent, string id, string result) =>
        agents.HasPendingAgentResult(parent, id, result);
    public void DismissAgentResult(string parent, string id, string result) =>
        agents.DismissAgentResult(parent, id, result);

    public bool UpdateCheckpoint(RunEffectIdentity identity, string messageId, StoredMessageStatus status,
        JsonObjectPayload patch, long at) =>
        checkpoints.UpdateCheckpoint(identity, messageId, status, patch, at);
    public IReadOnlyList<StoredMessage> CommitToolRound(RunEffectIdentity identity, IReadOnlyList<StoredMessage> messages, long at) =>
        checkpoints.CommitToolRound(identity, messages, at);
    public StoredMessage ContinueToolGeneration(RunEffectIdentity identity, string modelMessageId,
        string toolMessageId, JsonObjectPayload roundPayload, JsonObjectPayload aggregatePatch,
        IReadOnlyList<StoredMessage> results, long at) =>
        checkpoints.ContinueToolGeneration(identity, modelMessageId, toolMessageId, roundPayload,
            aggregatePatch, results, at);
    public void ReplaceOutputGraph(RunEffectIdentity identity, StoredRun run, StoredMessage output,
        StoredMessage expected, IReadOnlyList<BranchSelection> expectedSelections, long at, bool touchConversation) =>
        checkpoints.ReplaceOutputGraph(identity, run, output, expected, expectedSelections, at, touchConversation);
    public bool DeleteCompact(string conversationId, StoredMessage expected, long at) =>
        checkpoints.DeleteCompact(conversationId, expected, at);
    public bool MarkStopping(RunEffectIdentity identity, long at) => checkpoints.MarkStopping(identity, at);
    public bool FinishRun(RunEffectIdentity identity, RunStatus status, RunEndReason reason,
        IReadOnlyList<StoredCheckpoint> checkpoints, long at, bool markConversationUnread, bool intermediate = false) =>
        this.checkpoints.FinishRun(identity, status, reason, checkpoints, at, markConversationUnread, intermediate);

    public bool SelectMessageBranch(string conversationId, StoredMessage expected, string childId,
        IReadOnlyList<BranchSelection> expectedSelections, long at) =>
        branches.SelectMessageBranch(conversationId, expected, childId, expectedSelections, at);
    public bool DeleteMessageBranch(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> expectedSelections, long at, BranchRemovalConfirmation? confirmation = null) =>
        branches.DeleteMessageBranch(conversationId, expected, expectedSelections, at, confirmation);
    public StoredConversation CreateForkGraphWithMedia(DurableGraphSnapshot expected, DurableGraphSnapshot fork,
        string mediaRoot, CancellationToken token = default) =>
        branches.CreateForkGraphWithMedia(expected, fork, mediaRoot, token);
    public void CreateForkGraph(DurableGraphSnapshot expected, DurableGraphSnapshot fork) =>
        branches.CreateForkGraph(expected, fork);

    public IReadOnlySet<string> ReadGeneratingConversations() => edits.ReadGeneratingConversations();
    public string? ReadConversationModel(string id) => edits.ReadConversationModel(id);
    public void SetConversationModel(string id, string? expectedModel, string model, long at) =>
        edits.SetConversationModel(id, expectedModel, model, at);
    public bool TryUpdateTitle(string id, string expectedTitle, string title, long at, bool manual = true) =>
        edits.TryUpdateTitle(id, expectedTitle, title, at, manual);
    public bool TryTogglePin(string id, bool expected, long at) => edits.TryTogglePin(id, expected, at);
    public void RenameConversation(StoredConversation expected, string title, long at) =>
        edits.RenameConversation(expected, title, at);
    public void SetConversationPinned(StoredConversation expected, bool pinned, long at) =>
        edits.SetConversationPinned(expected, pinned, at);
    public bool HasSyncBinding(string id) => edits.HasSyncBinding(id);
    public void SetConversationSystemPrompt(StoredConversation expected, string? promptId, long at) =>
        edits.SetConversationSystemPrompt(expected, promptId, at);
    public void SetConversationGenerationParameters(string conversationId, GenerationParameters parameters, long at) =>
        edits.SetConversationGenerationParameters(conversationId, parameters, at);
    public JsonObject? ReadConversationSettings(string id) => edits.ReadConversationSettings(id);
    public bool PatchConversationSettings(string conversationId, JsonObject patch, long at, bool requireIdle = false,
        StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null, JsonObject? expectedSettings = null) =>
        edits.PatchConversationSettings(conversationId, patch, at, requireIdle,
            expected, model, systemPromptId, expectedGeneration, expectedSettings);

    public void SetSyncPaused(string pair, string id, bool paused) => lifecycle.SetSyncPaused(pair, id, paused);
    public void EvictSync(string pair, string id, long expectedDataChangedAt) =>
        lifecycle.EvictSync(pair, id, expectedDataChangedAt);
    public void ReopenSync(string pair, string id) => lifecycle.ReopenSync(pair, id);
    public string[] ReopeningSyncRoots(string pair) => lifecycle.ReopeningSyncRoots(pair);
    public void TrashSync(string pair, string id) => lifecycle.TrashSync(pair, id);
    public void EmptySyncTrash(string pair, IReadOnlyList<SyncItem> items) =>
        lifecycle.EmptySyncTrash(pair, items);
    public void PurgeSync(string pair, string id) => lifecycle.PurgeSync(pair, id);
    public void ExpireSyncTrash(string pair) => lifecycle.ExpireSyncTrash(pair);
    public bool ApplySyncState(string pair, string root, string json) =>
        lifecycle.ApplySyncState(pair, root, json);
    public string SaveSyncCopy(string pair, string id) => lifecycle.SaveSyncCopy(pair, id);
    public string RestoreSync(string pair, string id) => lifecycle.RestoreSync(pair, id);

    public bool CanSyncRoot(string pair, string root) => queries.CanSyncRoot(pair, root);
    public void ResolveSyncTitle(string pair, string id, string title) =>
        queries.ResolveSyncTitle(pair, id, title);
    public bool CanSendSyncState(string pair, string root, string state) =>
        queries.CanSendSyncState(pair, root, state);
    public IReadOnlyDictionary<string, string> ReadSyncStates(string pair) => queries.ReadSyncStates(pair);
    public IReadOnlyList<SyncItem> ListSyncItems(string pair) => queries.ListSyncItems(pair);
    public string? ActiveSyncRoot(string pair, string id) => queries.ActiveSyncRoot(pair, id);

    public sealed class SyncUnavailableException(string message, string code = "unsupported") : InvalidOperationException(message)
    {
        public string Code { get; } = code;
    }

    public sealed record AnswerBinding(string Root, string Wire, string Local, string Conversation, bool Imported, bool UserVideo = false);

    public IReadOnlyDictionary<string, string> SharedSync(string pair) => sharing.SharedSync(pair);
    public IReadOnlyDictionary<string, string> FullSync(string pair) => sharing.FullSync(pair);
    public string? SyncConversationId(string pair, string root) => sharing.SyncConversationId(pair, root);
    public void IncludeSharedHistory(string pair) => sharing.IncludeSharedHistory(pair);
    public string ShareSync(string pair, string conversationId, bool full = true) =>
        sharing.ShareSync(pair, conversationId, full);
    public void UnshareSync(string pair, string conversationId) => sharing.UnshareSync(pair, conversationId);
    public void ForgetSync(string pair, bool clearLocalTrash = false) => sharing.ForgetSync(pair, clearLocalTrash);
    public void ForgetLostSyncIdentity() => sharing.ForgetLostSyncIdentity();
    public IReadOnlyList<SyncChat> ExportSync(string pair) => sharing.ExportSync(pair);
    public SyncChat? ExportSyncRoot(string pair, string root) => sharing.ExportSyncRoot(pair, root);
    public SyncChat? ExportSyncRoot(string pair, string root, Action<string>? failure, bool allowPendingMedia = false) =>
        sharing.ExportSyncRoot(pair, root, failure, allowPendingMedia);

    public bool ApplySync(string pair, SyncChat chat, bool allowPendingMedia = false) =>
        imports.ApplySync(pair, chat, allowPendingMedia);
    public bool CanReceiveFull(string pair, string root) => imports.CanReceiveFull(pair, root);
    public AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null, bool userVideo = false) =>
        imports.AnswerMediaBinding(pair, message, root, userVideo);
    public string? RecentMedia(string root, string digest) => imports.RecentMedia(root, digest);

    public static string? AgentParent(StoredConversation? chat) => AgentRows.AgentParent(chat);

    public static bool IsManagedAttachment(string path, string root) => MediaPaths.IsManagedAttachment(path, root);

    public void Dispose()
    {
        lock (session.Gate) session.Connection.Dispose();
    }
}
