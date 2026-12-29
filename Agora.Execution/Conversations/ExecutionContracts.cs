using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed class DirectSendRequest
{
    public string ConversationId { get; }
    public JsonObjectPayload Input { get; }
    public string ModelName { get; }
    public string? ParentMessageId { get; }
    public string? ParentRunId { get; }
    public StoredConversation? NewConversation { get; }
    public string? ConversationModelId { get; }
    public bool TouchConversation { get; }
    public bool PersistInput { get; }
    public string? OutputMessageId { get; }
    public StoredMessage? ReplaceOutput { get; }
    public DraftConsumption? DraftConsumption { get; }
    public IReadOnlyList<BranchSelection>? ExpectedSelections { get; }

    public DirectSendRequest(string conversationId, JsonObjectPayload input, string modelName,
        string? parentMessageId = null, string? parentRunId = null, StoredConversation? newConversation = null,
        string? conversationModelId = null, bool touchConversation = true,
        IEnumerable<BranchSelection>? expectedSelections = null, string? outputMessageId = null,
        bool persistInput = true, StoredMessage? replaceOutput = null, DraftConsumption? draftConsumption = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        if (newConversation is not null && (newConversation.Id != conversationId || conversationModelId is null))
            throw new ArgumentException("New conversation must match admission and declare a selected model.");
        ConversationId = conversationId;
        Input = input;
        ModelName = modelName;
        ParentMessageId = parentMessageId;
        ParentRunId = parentRunId;
        NewConversation = newConversation;
        ConversationModelId = conversationModelId;
        TouchConversation = touchConversation;
        PersistInput = persistInput;
        OutputMessageId = outputMessageId;
        ReplaceOutput = replaceOutput;
        DraftConsumption = draftConsumption;
        if (replaceOutput is not null && (persistInput || replaceOutput.Id != outputMessageId ||
            replaceOutput.ConversationId != conversationId || replaceOutput.ParentId != parentMessageId || expectedSelections is null))
            throw new ArgumentException("Output replacement must retain the exact target ID, parent and conversation without input.");
        if (outputMessageId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(outputMessageId);
        ExpectedSelections = expectedSelections is null ? null : Array.AsReadOnly(expectedSelections.ToArray());
    }
}

public sealed class ExecutionOutcome
{
    public RunStatus Status { get; }
    public RunEndReason Reason { get; }
    public JsonObjectPayload Patch { get; }
    public bool MarkUnread { get; }
    public ExecutionOutcome(RunStatus status, RunEndReason reason, JsonObjectPayload patch, bool markUnread = true)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (status is not (RunStatus.Completed or RunStatus.Failed or RunStatus.Stopped) || !Enum.IsDefined(reason))
            throw new ArgumentException("Worker outcome must be a known terminal result.");
        Status = status;
        Reason = reason;
        Patch = patch;
        MarkUnread = markUnread;
    }
}

public sealed record ExecutionResult(RunStatus Status, bool Persisted, Exception? Error);

public sealed record ExecutionSettlement(ExecutionResult? Result, Exception? Failure);

public sealed class ExecutionRun
{
    public RunEffectIdentity Identity { get; }
    public Task<ExecutionResult> Completion { get; }
    public Task<bool> Acceptance { get; }
    // Display observers can detach independently of execution. Always consume a
    // fault even if the display stops waiting, without altering Completion.
    public async Task<ExecutionSettlement> ObserveCompletionAsync()
    {
        try { return new(await Completion.ConfigureAwait(false), null); }
        catch (Exception error) { return new(null, error); }
    }

    // Socket commands return once the local runtime owns durable input. A
    // disconnect stops the wait, while the runtime still owns settlement.
    internal static async Task<ExecutionRun> RequireAdmissionAsync(ExecutionRun? run, CancellationToken display = default)
    {
        if (run == null) throw new InvalidOperationException("Generation was not started.");
        _ = run.ObserveCompletionAsync();
        if (!await run.Acceptance.WaitAsync(display).ConfigureAwait(false))
            throw new InvalidOperationException("Generation input was not committed.");
        return run;
    }

    internal ExecutionRun(RunEffectIdentity identity, Task<ExecutionResult> completion, Task<bool> acceptance)
    {
        Identity = identity;
        Completion = completion;
        Acceptance = acceptance;
    }
}

public sealed class ExecutionContext
{
    public RunEffectIdentity Identity { get; private set; }
    public string ModelMessageId { get; private set; }
    public CancellationToken CancellationToken { get; }
    private readonly Func<StoredMessageStatus, JsonObjectPayload, Task<bool>> checkpoint;
    private readonly Func<StoredMessageStatus, JsonObjectPayload, Task<bool>> streaming;
    private readonly Func<ConversationCommand, Task<Transition>> dispatch;
    private readonly Func<RunEffectIdentity, string, JsonObjectPayload, JsonObjectPayload, IReadOnlyList<StoredMessage>, Task<bool>> continueTools;
    public Task<bool> CheckpointAsync(StoredMessageStatus status, JsonObjectPayload patch) => checkpoint(status, patch);
    // Publishes the in-flight snapshot to in-process display observers without a
    // durable write, so the visible cadence never waits on the disk.
    public Task<bool> PublishStreamingAsync(StoredMessageStatus status, JsonObjectPayload patch) => streaming(status, patch);
    internal Task<Transition> DispatchAsync(ConversationCommand command) => dispatch(command);
    internal Task<bool> ContinueToolsAsync(RunEffectIdentity commit, string toolMessageId, JsonObjectPayload roundPayload,
        JsonObjectPayload aggregatePatch, IReadOnlyList<StoredMessage> results)
        => continueTools(commit, toolMessageId, roundPayload, aggregatePatch, results);
    internal void Advance(RunEffectIdentity identity, string modelMessageId) { Identity = identity; ModelMessageId = modelMessageId; }
    internal ExecutionContext(RunEffectIdentity identity, string modelMessageId, CancellationToken cancellationToken,
        Func<StoredMessageStatus, JsonObjectPayload, Task<bool>> checkpoint,
        Func<StoredMessageStatus, JsonObjectPayload, Task<bool>> streaming,
        Func<ConversationCommand, Task<Transition>> dispatch,
        Func<RunEffectIdentity, string, JsonObjectPayload, JsonObjectPayload, IReadOnlyList<StoredMessage>, Task<bool>> continueTools)
    {
        Identity = identity;
        ModelMessageId = modelMessageId;
        CancellationToken = cancellationToken;
        this.checkpoint = checkpoint;
        this.streaming = streaming;
        this.dispatch = dispatch;
        this.continueTools = continueTools;
    }
}
