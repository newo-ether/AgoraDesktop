using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed class ConversationRuntime : IAsyncDisposable
{
    private readonly SqliteConversationStore store;
    private readonly RunOwnership turn;
    private readonly ConversationMailbox mailbox;
    private readonly RunAdmission admission;
    private readonly RunExecution execution;
    private readonly object disposalGate = new();
    private Task? disposal;
    private readonly GuidanceQueue queue;

    internal ConversationRuntime(string conversationId, SqliteConversationStore store)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ConversationId = conversationId;
        this.store = store;
        turn = new RunOwnership(conversationId);
        mailbox = new ConversationMailbox();
        admission = new RunAdmission(store);
        queue = new GuidanceQueue(store, turn, mailbox, StartGuidanceBatch, ReleaseAgentWhenIdle);
        execution = new RunExecution(mailbox, turn, store, queue.RetireAgentGuidance);
    }

    public string ConversationId { get; }
    internal event Action<string, bool, RunStatus, bool>? ReplyFinished;
    internal Action<string>? OnSettled { get; set; }
    internal Task<bool>? CurrentAcceptance => turn.Current?.Acceptance.Task;
    internal AgentCapacity? AgentSlots { get; init; }
    internal Task? CurrentCompletion => turn.Current?.Completion.Task;
    public Exception? PendingGuidanceError => queue.PendingGuidanceError;

    public Task<RunState> ReadStateAsync() => InvokeAsync(() => turn.State);

    public bool HasActiveRun => turn.HasActiveRun;

    public event Action<StreamingCheckpointUpdate>? StreamingCheckpointPublished
    {
        add => execution.StreamingCheckpointPublished += value;
        remove => execution.StreamingCheckpointPublished -= value;
    }

    public Task<bool> RecoverAsync(RunRecoverySnapshot expected, CancellationToken cancellationToken = default) =>
        execution.RecoverAsync(expected, cancellationToken);

    internal Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default, bool internalWork = false) =>
        mailbox.InvokeAsync(action, cancellationToken, internalWork);

    internal async Task<Transition> DispatchAsync(Func<ConversationCommand> factory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var pending = InvokeAsync(() => turn.Apply(factory()), cancellationToken);
        try
        {
            var result = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A claim reduced before cancellation must be explicitly abandoned by its exact identity.
            try
            {
                var result = await pending.ConfigureAwait(false);
                var claim = result.Effects.OfType<RunEffect.PersistAcceptedInput>().SingleOrDefault();
                if (claim is not null)
                    await InvokeAsync(() => turn.Apply(new ConversationCommand.SendLaunchAbandoned(claim.Identity))).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            throw;
        }
    }

    internal Action? BeforeAdmissionCommit
    {
        get => admission.BeforeAdmissionCommit;
        set => admission.BeforeAdmissionCommit = value;
    }

    internal Action? AfterAdmissionCommit
    {
        get => admission.AfterAdmissionCommit;
        set => admission.AfterAdmissionCommit = value;
    }

    internal Action? BeforeCheckpointWrite
    {
        get => execution.BeforeCheckpointWrite;
        set => execution.BeforeCheckpointWrite = value;
    }

    public Task<ExecutionRun?> SendAsync(DirectSendRequest request,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(worker);
        if (request.ConversationId != ConversationId) throw new ArgumentException("Request belongs to another conversation.");
        return InvokeAsync(() => StartSend(request, worker, cancellationToken), cancellationToken);
    }

    private ExecutionRun? StartGuidanceBatch(PreparedGuidance prepared, Guidance[]? batch) =>
        StartSend(prepared.Request, prepared.Worker, CancellationToken.None, claimedBatch: true, batch: batch);

    private ExecutionRun? StartSend(DirectSendRequest request,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken cancellationToken, bool claimedBatch = false,
        Guidance[]? batch = null)
    {
        var runId = Guid.NewGuid().ToString("N");
        var modelId = request.OutputMessageId ?? Guid.NewGuid().ToString("N");
        var identity = new RunEffectIdentity(ConversationId, turn.NextOwnerToken(), runId, 0, "input-" + runId);
        var transition = turn.Apply(new ConversationCommand.SendRequested(identity, directOnly: true,
            hasPendingGuidance: !claimedBatch && queue.HasItems));
        if (!transition.Effects.OfType<RunEffect.PersistAcceptedInput>().Any()) return null;
        var work = RunAdmission.Prepare(identity, modelId, request, worker, cancellationToken, batch);
        turn.Claim(work);
        work.CallerRegistration = cancellationToken.UnsafeRegister(ignored =>
        {
            _ = CancelAcceptedAsync(work);
        }, null);
        work.Processing = mailbox.Track(Task.Run(async () => { await AdmitAndExecuteAsync(work).ConfigureAwait(false); return true; }));
        return new ExecutionRun(identity, work.Completion.Task, work.Acceptance.Task);
    }

    private async Task CancelAcceptedAsync(AcceptedRun work)
    {
        try { await mailbox.InvokeOwnedAsync(() => execution.RequestOwnedStop(work)).ConfigureAwait(false); }
        catch (Exception error) { work.Completion.TrySetException(error); }
    }

    private async Task AdmitAndExecuteAsync(AcceptedRun work)
    {
        try
        {
            var (durable, admissionError) = admission.Commit(work);
            if (durable is null)
            {
                await mailbox.InvokeOwnedAsync(() =>
                {
                    turn.Apply(new ConversationCommand.InputPersistenceFailed(work.Identity));
                    turn.Apply(new ConversationCommand.SendLaunchAbandoned(work.Identity));
                    if (turn.State is RunState.Stopping stopping && stopping.Identity.RunId is null)
                        turn.Apply(new ConversationCommand.CoroutineSettled(stopping.Identity));
                    work.ExecutionSettled.TrySetResult();
                    turn.Release(work);
                    queue.AdmissionFailed(work);
                    work.Completion.TrySetException(admissionError ?? new InvalidOperationException("Admission did not commit."));
                    return true;
                }).ConfigureAwait(false);
                return;
            }
            work.Acceptance.TrySetResult(true);
            await mailbox.InvokeOwnedAsync(() =>
            {
                execution.BindCommitted(work, admissionError, AgentSlots);
                return true;
            }).ConfigureAwait(false);
            var result = await execution.ExecuteWorkerAsync(work).ConfigureAwait(false);
            await mailbox.InvokeOwnedAsync(() =>
            {
                if (result.Persisted && turn.State is RunState.Idle) turn.Release(work);
                queue.ContinueAfterRun(work, result);
                ReleaseAgentWhenIdle();
                work.Completion.TrySetResult(result);
                if (result.Persisted && !work.Handoff && !work.AutomaticCompact && !work.IsCompact &&
                    result.Status is RunStatus.Completed or RunStatus.Failed)
                    ReplyFinished?.Invoke(ConversationId, work.Request.NewConversation != null, result.Status,
                        Guidance.InputSourceKind(work.Request.Input) is MessageSource.TaskKind or MessageSource.LoopKind);
                if (result.Persisted && CanAdmitAutomation && !work.Handoff && !work.AutomaticCompact) OnSettled?.Invoke(ConversationId);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) { work.Completion.TrySetException(error); }
        finally
        {
            work.Acceptance.TrySetResult(false);
            try
            {
                await work.CallerRegistration.DisposeAsync().ConfigureAwait(false);
                await work.CancelWork.ConfigureAwait(false);
            }
            finally
            {
                if ((work.Completion.Task.IsCompletedSuccessfully && work.Completion.Task.Result.Persisted) || turn.Current != work)
                    work.Cancellation.Dispose();
            }
        }
    }

    public Task<ExecutionResult?> StopAsync(CancellationToken cancellationToken = default) =>
        StopExpectedAsync(null, cancellationToken);

    public async Task<ExecutionResult?> StopExpectedAsync(string? expected, CancellationToken cancellationToken = default)
    {
        var pending = await InvokeAsync(() =>
        {
            if (expected != null && turn.Current?.CurrentIdentity.RunId != expected) return null;
            queue.CancelFollowUp(block: turn.Current?.AutomaticCompact == true);
            return turn.Current is null ? null : execution.RequestOwnedStop(turn.Current);
        }, cancellationToken).ConfigureAwait(false);
        return pending is null ? null : await pending.ConfigureAwait(false);
    }

    internal void ReleaseAgentWhenIdle()
    {
        if (turn.Current == null && !queue.HasPending) AgentSlots?.Release(ConversationId);
    }

    public event Action? QueueChanged
    {
        add => queue.QueueChanged += value;
        remove => queue.QueueChanged -= value;
    }

    public Task<QueuedMessage[]> ReadQueueAsync() => queue.ReadQueueAsync();
    internal Task<QueuedMessage[]> ReadManualQueueAsync() => queue.ReadManualQueueAsync();
    public Task<bool> RemoveQueuedAsync(string id) => queue.RemoveQueuedAsync(id);
    internal Task<bool> RemoveManualQueuedAsync(string id, CancellationToken token) => queue.RemoveManualQueuedAsync(id, token);
    public Task RetryGuidanceAsync() => queue.RetryGuidanceAsync();
    public Task<int> PendingGuidanceCountAsync() => queue.PendingGuidanceCountAsync();

    public Task<SendReceipt> SendOrQueueAsync(JsonObjectPayload input, Func<JsonObjectPayload, DirectSendRequest> buildRequest,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken token = default) =>
        SendOrQueuePreparedAsync(input, buildRequest, worker, null, token);

    internal Task<SendReceipt> SendOrQueuePreparedAsync(JsonObjectPayload input, Func<JsonObjectPayload, DirectSendRequest> buildRequest,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, Func<Task<PreparedGuidance?>>? prepare,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(buildRequest);
        ArgumentNullException.ThrowIfNull(worker);
        return SendOrQueueBatchAsync(input, (value, _, _) => new(buildRequest(value), worker), prepare, token);
    }

    internal Task<SendReceipt> SendOrQueueBatchAsync(JsonObjectPayload input,
        BuildGuidance build, Func<Task<PreparedGuidance?>>? prepare,
        CancellationToken token, bool requiresExistingHistory = false, VoiceAdmission? voice = null,
        RemoteInputIdentity? remote = null, DraftConsumption? draft = null, CancellationToken admissionClosed = default,
        Func<IReadOnlySet<string>>? deniedGroups = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(build);
        UserInputPayload.Validate(input);
        if (remote != null)
        {
            // The receipt is trusted transport metadata, never an input field supplied by the composer.
            ArgumentException.ThrowIfNullOrWhiteSpace(remote.ClientId);
            var value = System.Text.Json.Nodes.JsonNode.Parse(input.Json)!.AsObject();
            value["filoClientId"] = remote.ClientId;
            input = new JsonObjectPayload(value.ToJsonString());
        }
        return InvokeAsync(() =>
        {
            if (remote != null)
            {
                var graph = store.ReadSnapshot(ConversationId);
                bool Duplicate(StoredMessage m) => m.Role == StoredMessageRole.User && Guidance.ClientOf(m.Payload) == remote.ClientId;
                if (remote.Existing != (graph != null) || graph?.Messages.Any(Duplicate) == true ||
                    queue.ContainsRemote(remote.ClientId) || turn.Current?.Messages.Any(Duplicate) == true ||
                    !remote.Existing && (turn.State is not RunState.Idle || queue.HasItems))
                    throw new InvalidOperationException();
            }
            // A fresh chat has no context to compact. Admit its first turn directly
            // so the caller can await durable acceptance before switching owners.
            bool direct = turn.State is RunState.Idle && !queue.HasItems &&
                (prepare is null || requiresExistingHistory && store.ReadChatHeader(ConversationId) is null);
            admissionClosed.ThrowIfCancellationRequested();
            if (remote != null) token.ThrowIfCancellationRequested();
            if (direct)
            {
                var (request, worker) = build(input, draft, null);
                queue.ValidateGuidanceRequest(request);
                // A remote installation owns admission through the mailbox wait.
                // Once admitted, the desktop owns the turn across disconnects.
                admissionClosed.ThrowIfCancellationRequested();
                if (remote != null) token.ThrowIfCancellationRequested();
                queue.AllowAutomatic();
                return new SendReceipt(StartSend(request, worker, remote == null ? token : CancellationToken.None), false);
            }
            return queue.Enqueue(input, build, prepare, voice, draft, deniedGroups);
        }, token);
    }

    internal Task BlockAutomaticGuidanceAsync(ExecutionContext context) => queue.BlockAutomaticGuidanceAsync(context);

    internal Task HandoffToolBoundaryAsync(ExecutionContext context, PreparedGuidance? compact,
        Func<JsonObjectPayload, DirectSendRequest> build, Func<ExecutionContext, Task<ExecutionOutcome>> worker) =>
        queue.HandoffToolBoundaryAsync(context, compact, build, worker);

    internal bool CanAdmitAutomation => queue.CanAdmitAutomation;

    internal ExecutionRun? StartAutomation(DirectSendRequest request, Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken token) =>
        CanAdmitAutomation ? StartSend(request, worker, token) : null;

    internal string? QueueAgentInput(JsonObjectPayload input, BuildGuidance build,
        Func<Task<PreparedGuidance?>>? prepare, string? child = null, string? result = null, IReadOnlySet<string>? deniedGroups = null) =>
        queue.QueueAgentInput(input, build, prepare, child, result, deniedGroups);

    internal void DrainAgentInput() => queue.DrainGuidance();

    internal Task ReserveGraphMaintenanceAsync() => InvokeAsync(() =>
    {
        if (mailbox.Maintenance || turn.State is not RunState.Idle || turn.Current is not null || queue.RequiresGraph)
            throw new InvalidOperationException("Import requires every conversation to be idle without pending guidance.");
        mailbox.SetMaintenance(true);
        return true;
    }, internalWork: true);

    // Called only after the root is reserved. Block new submissions and let the
    // ordinary cancellation and persistence path finish before removing any row.
    internal Task<Task?> ReserveChildDeletionAsync(string parent) => InvokeAsync(() =>
    {
        if (Agora.Storage.SqliteConversationStore.AgentParent(store.ReadChatHeader(ConversationId)) != parent)
            throw new InvalidOperationException("The child no longer belongs to this conversation.");
        queue.CancelFollowUp();
        var work = turn.Current;
        if (work != null) execution.RequestOwnedStop(work);
        mailbox.SetMaintenance(true);
        return (Task?)work?.Completion.Task;
    });

    internal Task EndChildDeletionAsync(bool deleted) => mailbox.InvokeOwnedAsync(() =>
    {
        mailbox.SetMaintenance(deleted);
        if (deleted)
        {
            queue.ClearForDeletion(() =>
            {
                OnSettled = null;
                AgentSlots?.Release(ConversationId);
            });
        }
        else queue.DrainGuidance();
        return true;
    });

    // Called from the mailbox after a branch or agent deletion commits.
    internal void SealDeletedGraph() => mailbox.SetMaintenance(true);

    internal Task ReleaseGraphMaintenanceAsync() => InvokeAsync(() => { mailbox.SetMaintenance(false); return true; }, internalWork: true);

    internal ExecutionRun? StartGraphGeneration(PreparedGuidance prepared, CancellationToken token) =>
        StartSend(prepared.Request, prepared.Worker, token);

    public Task<T> MutateIdleGraphAsync<T>(Func<T> mutation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        return InvokeAsync(() =>
        {
            if (turn.State is not RunState.Idle || turn.Current is not null || queue.HasItems)
                throw new InvalidOperationException("Graph edits require an idle conversation without pending guidance.");
            return mutation();
        }, token);
    }

    // Check the reducer-owned identity inside the mailbox immediately before the mutation.
    internal bool OwnsToolBatch(RunEffectIdentity owner) =>
        turn.State is RunState.Active { ToolPhase: RunToolPhase.Executing current } && current.BatchIdentity == owner;

    public ValueTask DisposeAsync()
    {
        lock (disposalGate)
        {
            mailbox.BeginClosing();
            return new ValueTask(disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var resources = await mailbox.InvokeOwnedAsync(() =>
        {
            if (turn.Current is not null && turn.State is not RunState.Stopping &&
                turn.State is not RunState.Finalizing { PersistenceFailureReported: true }) execution.RequestOwnedStop(turn.Current);
            return (Tasks: mailbox.CaptureTasks(), Work: turn.Current);
        }).ConfigureAwait(false);
        Exception? failure = null;
        bool unsettled = false;
        try { await Task.WhenAll(resources.Tasks).ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try
        {
            unsettled = await mailbox.InvokeOwnedAsync(() => turn.State is not RunState.Idle &&
                (resources.Work is not null || turn.State is RunState.Recovering)).ConfigureAwait(false);
        }
        catch (Exception error) { failure ??= error; }
        finally
        {
            try
            {
                if (resources.Work is not null)
                {
                    await resources.Work.CallerRegistration.DisposeAsync().ConfigureAwait(false);
                    await resources.Work.CancelWork.ConfigureAwait(false);
                }
            }
            catch (Exception error) { failure ??= error; }
            finally
            {
                resources.Work?.Cancellation.Dispose();
                await mailbox.CompleteAsync().ConfigureAwait(false);
            }
        }
        if (unsettled) throw new InvalidOperationException("Runtime closed with unsuccessful durable settlement; explicit reopen recovery is required.", failure);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
