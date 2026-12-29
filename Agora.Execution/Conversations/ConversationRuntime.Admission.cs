using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    internal event Action<string, bool, RunStatus, bool>? ReplyFinished;

    private sealed class AcceptedRun
    {
        public required RunEffectIdentity Identity { get; init; }
        public required RunEffectIdentity CurrentIdentity { get; set; }
        public required string CurrentModelId { get; set; }
        public bool Handoff { get; set; }
        public bool AutomaticCompact { get; set; }
        public ExecutionContext? Context { get; set; }
        public required DirectSendRequest Request { get; init; }
        public Guidance[]? ClaimedGuidance { get; set; }
        public required StoredRun Run { get; init; }
        public required StoredMessage[] Messages { get; set; }
        public required Func<ExecutionContext, Task<ExecutionOutcome>> Worker { get; init; }
        public required CancellationToken CallerCancellation { get; init; }
        public CancellationTokenRegistration CallerRegistration;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<bool> Acceptance { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ExecutionResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ExecutionSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Processing { get; set; } = Task.CompletedTask;
        public Task CancelWork { get; set; } = Task.CompletedTask;
        public Task<ExecutionOutcome>? WorkerTask { get; set; }
        public Task CheckpointTail { get; set; } = Task.CompletedTask;
        public Task<ExecutionResult>? TerminalWrite { get; set; }
    }
    private AcceptedRun? ownedRun;
    internal Action<string>? OnSettled { get; set; }
    internal Task<bool>? CurrentAcceptance => ownedRun?.Acceptance.Task;
    internal AgentCapacity? AgentSlots { get; init; }

    internal void ReleaseAgentWhenIdle()
    {
        if (ownedRun == null && guidance.Count == 0 && !preparingGuidance) AgentSlots?.Release(ConversationId);
    }

    internal Task? CurrentCompletion => ownedRun?.Completion.Task;
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    // Deterministic fault injection at the actual commit boundary, unavailable to application callers.
    internal Action? BeforeAdmissionCommit { get; set; }
    internal Action? AfterAdmissionCommit { get; set; }

    public Task<ExecutionRun?> SendAsync(DirectSendRequest request,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(worker);
        if (request.ConversationId != ConversationId) throw new ArgumentException("Request belongs to another conversation.");
        return InvokeAsync(() => StartSend(request, worker, cancellationToken), cancellationToken);
    }

    private ExecutionRun? StartSend(DirectSendRequest request,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken cancellationToken, bool claimedBatch = false,
        Guidance[]? batch = null)
    {
            var runId = Guid.NewGuid().ToString("N");
            var userId = Guid.NewGuid().ToString("N");
            var modelId = request.OutputMessageId ?? Guid.NewGuid().ToString("N");
            var identity = new RunEffectIdentity(ConversationId, NextOwnerToken(), runId, 0, "input-" + runId);
            var transition = Apply(new ConversationCommand.SendRequested(identity, directOnly: true,
                hasPendingGuidance: !claimedBatch && guidance.Count != 0));
            if (!transition.Effects.OfType<RunEffect.PersistAcceptedInput>().Any()) return null;
            var at = Now();
            var work = new AcceptedRun
            {
                Identity = identity, CurrentIdentity = identity, CurrentModelId = modelId,
                Request = request, Worker = worker, CallerCancellation = cancellationToken,
                Run = new StoredRun(runId, ConversationId, request.ParentRunId, RunStatus.Active, 0, at, at),
                Messages = request.PersistInput
                    ? [new StoredMessage(userId, ConversationId, request.ParentMessageId, runId, 0,
                        StoredMessageRole.User, StoredMessageStatus.Success, at, consumedAtPass: 0, payload: request.Input),
                        new StoredMessage(modelId, ConversationId, userId, runId, 1, StoredMessageRole.Model,
                            StoredMessageStatus.Sending, at, request.ModelName, payload: new JsonObjectPayload("{\"text\":\"\"}"))]
                    : [new StoredMessage(modelId, ConversationId, request.ParentMessageId, runId, 0, StoredMessageRole.Model,
                        StoredMessageStatus.Sending, at, request.ModelName, payload: new JsonObjectPayload("{\"text\":\"\"}"))]
            };
            if (batch != null && batch.Any(g => g.HasSource || g.RemoteClientId != null))
            {
                // Android QueuedGuidanceDrainExecutor: every queued send keeps its own bubble, so a
                // message keeps its origin and its remote acknowledgement across a merged batch.
                var parent = request.ParentMessageId;
                var rows = new List<StoredMessage>();
                foreach (var item in batch)
                {
                    var id = Guid.NewGuid().ToString("N");
                    rows.Add(new StoredMessage(id, ConversationId, parent, runId, rows.Count, StoredMessageRole.User,
                        StoredMessageStatus.Success, at, consumedAtPass: 0, payload: item.Input));
                    parent = id;
                }
                rows.Add(new StoredMessage(modelId, ConversationId, parent, runId, rows.Count, StoredMessageRole.Model,
                    StoredMessageStatus.Sending, at, request.ModelName, payload: new JsonObjectPayload("{\"text\":\"\"}")));
                work.Messages = rows.ToArray();
            }
            ownedRun = work;
            work.CallerRegistration = cancellationToken.UnsafeRegister(ignored =>
            {
                _ = CancelAcceptedAsync(work);
            }, null);
            work.Processing = Track(Task.Run(async () => { await AdmitAndExecuteAsync(work).ConfigureAwait(false); return true; }));
            return new ExecutionRun(identity, work.Completion.Task, work.Acceptance.Task);
    }

    private async Task CancelAcceptedAsync(AcceptedRun work)
    {
        try { await InvokeOwnedAsync(() => RequestOwnedStop(work)).ConfigureAwait(false); }
        catch (Exception error) { work.Completion.TrySetException(error); }
    }

    private async Task AdmitAndExecuteAsync(AcceptedRun work)
    {
        try
        {
            Exception? admissionError = null;
            try
            {
                BeforeAdmissionCommit?.Invoke();
                if (work.Request.ReplaceOutput is { } target)
                    store.ReplaceOutputGraph(work.Identity, work.Run, work.Messages.Single(), target,
                        work.Request.ExpectedSelections!, Now(), work.Request.TouchConversation);
                else
                    store.CommitAdmission(work.Identity, work.Run, work.Messages,
                        work.Messages.Select(message => new BranchSelection(message.ParentId, message.Id)).ToArray(),
                        work.Request.ConversationModelId, Now(), work.Request.TouchConversation,
                        work.Request.NewConversation, work.Request.ExpectedSelections, work.Request.DraftConsumption);
                AfterAdmissionCommit?.Invoke();
            }
            catch (Exception error) { admissionError = error; }
            // Never abandon an uncertain transaction without re-reading the exact proposed Run.
            var durable = store.FindRun(ConversationId, work.Identity.RunId);
            if (durable is null)
            {
                await InvokeOwnedAsync(() =>
                {
                    Apply(new ConversationCommand.InputPersistenceFailed(work.Identity));
                    Apply(new ConversationCommand.SendLaunchAbandoned(work.Identity));
                    if (state is RunState.Stopping stopping && stopping.Identity.RunId is null)
                        Apply(new ConversationCommand.CoroutineSettled(stopping.Identity));
                    work.ExecutionSettled.TrySetResult();
                    if (ReferenceEquals(ownedRun, work)) ownedRun = null;
                    if (work.ClaimedGuidance is not null) { guidance.InsertRange(0, work.ClaimedGuidance); NotifyQueue(); }
                    ReleaseAgentWhenIdle();
                    if (work.AutomaticCompact) { blockAutomaticGuidance = true; afterCompact = null; skipGuidancePreparation = false; }
                    work.Completion.TrySetException(admissionError ?? new InvalidOperationException("Admission did not commit."));
                    return true;
                }).ConfigureAwait(false);
                return;
            }
            work.Acceptance.TrySetResult(true);
            await InvokeOwnedAsync(() =>
            {
                if (admissionError is not null || work.CallerCancellation.IsCancellationRequested) RequestOwnedStop(work);
                var bound = Apply(new ConversationCommand.InputPersisted(work.Identity));
                var stop = bound.Effects.OfType<RunEffect.FinalizeStop>().SingleOrDefault();
                if (stop is not null) ScheduleStop(work, stop);
                else if (bound.NewState is RunState.Active active && active.Identity == work.Identity.RunIdentity())
                {
                    work.Context = CreateContext(work);
                    work.WorkerTask = Task.Run(async () =>
                    {
                        if (AgentSlots != null && SqliteConversationStore.AgentParent(store.ReadChatHeader(ConversationId)) is { } parent)
                            await AgentSlots.EnterAsync(parent, ConversationId, work.Cancellation.Token).ConfigureAwait(false);
                        return await work.Worker(work.Context).ConfigureAwait(false);
                    });
                }
                else throw new InvalidOperationException("Committed input lost its exact process owner.");
                return true;
            }).ConfigureAwait(false);
            var result = await ExecuteWorkerAsync(work).ConfigureAwait(false);
            await InvokeOwnedAsync(() =>
            {
                if (result.Persisted && state is RunState.Idle && ReferenceEquals(ownedRun, work)) ownedRun = null;
                ContinueAfterRun(work, result);
                ReleaseAgentWhenIdle();
                work.Completion.TrySetResult(result);
                if (result.Persisted && !work.Handoff && !work.AutomaticCompact &&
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
                if ((work.Completion.Task.IsCompletedSuccessfully && work.Completion.Task.Result.Persisted) || ownedRun != work)
                    work.Cancellation.Dispose();
            }
        }
    }
}
