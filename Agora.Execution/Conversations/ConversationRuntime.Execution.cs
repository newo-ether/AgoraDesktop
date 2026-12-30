using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    public Task<ExecutionResult?> StopAsync(CancellationToken cancellationToken = default) =>
        StopExpectedAsync(null, cancellationToken);

    public async Task<ExecutionResult?> StopExpectedAsync(string? expected, CancellationToken cancellationToken = default)
    {
        var pending = await InvokeAsync(() =>
        {
            if (expected != null && ownedRun?.CurrentIdentity.RunId != expected) return null;
            afterRun = null;
            afterCompact = null;
            if (ownedRun?.AutomaticCompact == true) blockAutomaticGuidance = true;
            return ownedRun is null ? null : RequestOwnedStop(ownedRun);
        }, cancellationToken).ConfigureAwait(false);
        return pending is null ? null : await pending.ConfigureAwait(false);
    }

    private Task<ExecutionResult> RequestOwnedStop(AcceptedRun work)
    {
        if (!ReferenceEquals(ownedRun, work)) return work.Completion.Task;
        var identity = state switch
        {
            RunState.Preparing preparing => preparing.OwnerIdentity,
            RunState.Active active => active.Identity,
            RunState.Stopping stopping => stopping.Identity,
            RunState.Finalizing finalizing => finalizing.Identity,
            _ => null
        };
        if (identity is null) return work.TerminalWrite ?? work.Completion.Task;
        var stopId = identity.RunId is null ? null : "stop-" + identity.OwnerToken.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var transition = Apply(new ConversationCommand.StopRequested(identity,
            coroutineAlreadySettled: work.ExecutionSettled.Task.IsCompleted, requiresPersistence: identity.RunId is not null,
            effectId: stopId));
        if (transition.Effects.OfType<RunEffect.CancelProviderPass>().Any())
            work.CancelWork = work.Cancellation.CancelAsync();
        var effect = transition.Effects.OfType<RunEffect.FinalizeStop>().SingleOrDefault();
        if (effect is not null) ScheduleStop(work, effect);
        return work.TerminalWrite ?? work.Completion.Task;
    }

    private void ScheduleStop(AcceptedRun work, RunEffect.FinalizeStop effect) =>
        work.TerminalWrite = Track(Task.Run(() => PersistStopAsync(work, effect)));

    private async Task<ExecutionResult> ExecuteWorkerAsync(AcceptedRun work)
    {
        ExecutionOutcome? outcome = null;
        Exception? workerError = null;
        if (work.WorkerTask is not null)
        {
            try
            {
                outcome = await work.WorkerTask.ConfigureAwait(false);
                ArgumentNullException.ThrowIfNull(outcome);
            }
            catch (ToolBoundaryHandoff)
            {
                outcome = new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted,
                    JsonObjectPayload.Empty, markUnread: false);
            }
            catch (Exception error)
            {
                workerError = error;
                outcome = new ExecutionOutcome(RunStatus.Failed, RunEndReason.ProviderError,
                    new JsonObjectPayload("{\"text\":\"Execution failed.\"}"));
            }
        }
        var write = await InvokeOwnedAsync(() =>
        {
            if (state is RunState.Active && outcome is not null)
            {
                var requested = Apply(new ConversationCommand.FinalizationRequested(TerminalIdentity(work),
                    outcome.Status, outcome.Reason, outcome.MarkUnread));
                var effect = requested.Effects.OfType<RunEffect.FinalizeRun>().Single();
                work.TerminalWrite = Track(Task.Run(() => PersistOutcomeAsync(work, effect, outcome, workerError)));
            }
            return work.TerminalWrite ?? throw new InvalidOperationException("Execution ended without a terminal owner.");
        }).ConfigureAwait(false);
        try
        {
            // Cancellation callbacks may still own foreground jobs after the worker has unwound.
            await work.CancelWork.ConfigureAwait(false);
        }
        finally
        {
            await InvokeOwnedAsync(() =>
            {
                Apply(new ConversationCommand.CoroutineSettled(work.CurrentIdentity.RunIdentity()));
                work.ExecutionSettled.TrySetResult();
                return true;
            }).ConfigureAwait(false);
        }
        return await write.ConfigureAwait(false);
    }

    private static RunEffectIdentity TerminalIdentity(AcceptedRun work) =>
        new(work.CurrentIdentity.ConversationId, work.CurrentIdentity.OwnerToken, work.CurrentIdentity.RunId,
            work.CurrentIdentity.Pass, "finalize-" + work.CurrentIdentity.RunId);

    private async Task<ExecutionResult> PersistOutcomeAsync(AcceptedRun work, RunEffect.FinalizeRun effect,
        ExecutionOutcome outcome, Exception? workerError)
    {
        bool success = false;
        Exception? failure = workerError;
        try
        {
            try { await work.CheckpointTail.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            var messageStatus = outcome.Status switch
            {
                RunStatus.Completed => StoredMessageStatus.Success,
                RunStatus.Stopped => StoredMessageStatus.Stopped,
                _ => StoredMessageStatus.Error
            };
            success = store.FinishRun(effect.Identity, effect.Status, effect.Reason,
                [new StoredCheckpoint(work.CurrentModelId, messageStatus, outcome.Patch)], Now(), effect.MarkConversationUnread, work.Handoff || work.AutomaticCompact);
        }
        catch (Exception error) { failure = error; }
        await InvokeOwnedAsync(() => Apply(new ConversationCommand.FinalizationCompleted(effect.Identity, success))).ConfigureAwait(false);
        await work.ExecutionSettled.Task.ConfigureAwait(false);
        return new ExecutionResult(outcome.Status, success, failure);
    }

    private async Task<ExecutionResult> PersistStopAsync(AcceptedRun work, RunEffect.FinalizeStop effect)
    {
        bool success = false;
        Exception? failure = null;
        try
        {
            try { await work.CheckpointTail.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            store.MarkStopping(effect.Identity, Now());
            success = store.FinishRun(effect.Identity, RunStatus.Stopped, RunEndReason.UserStopped, [], Now(), false);
        }
        catch (Exception error) { failure = error; }
        await InvokeOwnedAsync(() => Apply(new ConversationCommand.PersistenceSettled(effect.Identity, success))).ConfigureAwait(false);
        await work.ExecutionSettled.Task.ConfigureAwait(false);
        await InvokeOwnedAsync(() =>
        {
            if (success && state is RunState.Idle && ReferenceEquals(ownedRun, work)) ownedRun = null;
            if (success && work.Processing.IsCompleted) work.Cancellation.Dispose();
            return true;
        }).ConfigureAwait(false);
        return new ExecutionResult(RunStatus.Stopped, success, failure);
    }

    internal Action? BeforeCheckpointWrite { get; set; }

    public event Action<StreamingCheckpointUpdate>? StreamingCheckpointPublished;

    private async Task<bool> PublishStreamingAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var owned = await InvokeOwnedAsync(() =>
            ReferenceEquals(ownedRun, work) && state is RunState.Active active &&
            active.Identity == work.CurrentIdentity.RunIdentity() && !active.CoroutineSettled).ConfigureAwait(false);
        if (!owned) return false;
        // Raised off the mailbox so a slow display handler never delays a run command.
        StreamingCheckpointPublished?.Invoke(new StreamingCheckpointUpdate(ConversationId,
            work.CurrentModelId, status, patch));
        return true;
    }

    private async Task<bool> QueueCheckpointAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var write = await InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(ownedRun, work) || state is not RunState.Active active ||
                active.Identity != work.CurrentIdentity.RunIdentity() || active.CoroutineSettled)
                return Task.FromResult(false);
            var identity = work.CurrentIdentity;
            var modelId = work.CurrentModelId;
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception) { /* Each failed write is reported to its caller; later checkpoints are independent. */ }
                BeforeCheckpointWrite?.Invoke();
                return store.UpdateCheckpoint(identity, modelId, status, patch, Now());
            });
            work.CheckpointTail = next;
            return Track(next);
        }).ConfigureAwait(false);
        return await write.ConfigureAwait(false);
    }

    public async Task<bool> RecoverAsync(RunRecoverySnapshot expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.ConversationId != ConversationId) throw new ArgumentException("Recovery belongs to another conversation.");
        var operation = await InvokeAsync(() =>
        {
            if (ownedRun is not null || acceptedTasks.Any(task => !task.IsCompleted)) return Task.FromResult(false);
            var transition = Apply(new ConversationCommand.Recover(expected));
            var effect = transition.Effects.OfType<RunEffect.RecoverDurableRun>().SingleOrDefault();
            return effect is null ? Task.FromResult(false) : Track(Task.Run(async () =>
            {
                bool success = false;
                Exception? failure = null;
                try { success = store.Recovery.RecoverOrphan(expected, Now()); }
                catch (Exception error) { failure = error; }
                await InvokeOwnedAsync(() => Apply(new ConversationCommand.RecoveryCompleted(effect.Identity, success))).ConfigureAwait(false);
                if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return success;
            }));
        }, cancellationToken).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    private ExecutionContext CreateContext(AcceptedRun work) => new(work.CurrentIdentity, work.CurrentModelId,
        work.Cancellation.Token, (status, patch) => QueueCheckpointAsync(work, status, patch),
        (status, patch) => PublishStreamingAsync(work, status, patch),
        command => InvokeOwnedAsync(() => Apply(command)),
        (commit, toolMessageId, roundPayload, aggregatePatch, results) =>
            ContinueToolsAsync(work, commit, toolMessageId, roundPayload, aggregatePatch, results));

    private async Task<bool> ContinueToolsAsync(AcceptedRun work, RunEffectIdentity commit, string toolMessageId,
        JsonObjectPayload roundPayload, JsonObjectPayload aggregatePatch, IReadOnlyList<StoredMessage> results)
    {
        var operation = await InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(ownedRun, work) || state is not RunState.Active active ||
                active.ToolPhase is not RunToolPhase.Committing phase || phase.CommitIdentity != commit)
                return Task.FromResult(false);
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                return await InvokeOwnedAsync(() =>
                {
                    if (state is not RunState.Active current || current.ToolPhase is not RunToolPhase.Committing pending ||
                        pending.CommitIdentity != commit) return false;
                    StoredMessage model;
                    try
                    {
                        // Stop cannot interleave between durable pass advance and its exact reducer bind.
                        model = store.ContinueToolGeneration(commit, work.CurrentModelId, toolMessageId,
                            roundPayload, aggregatePatch, results, Now());
                    }
                    catch
                    {
                        Apply(new ConversationCommand.ToolRoundCommitted(commit, false));
                        throw;
                    }
                    RetireAgentGuidance();
                    var completed = Apply(new ConversationCommand.ToolRoundCommitted(commit, true));
                    if (!completed.Effects.OfType<RunEffect.ContinueProviderPass>().Any())
                        throw new InvalidOperationException("Committed tools lost continuation authority.");
                    var identity = new RunEffectIdentity(commit.ConversationId, commit.OwnerToken, commit.RunId,
                        checked(commit.Pass + 1), "pass-" + checked(commit.Pass + 1));
                    var bound = Apply(new ConversationCommand.BindRun(identity.RunIdentity()));
                    if (bound.Rejection is not null) throw new InvalidOperationException("Committed pass could not bind.");
                    work.CurrentIdentity = identity;
                    work.CurrentModelId = model.Id;
                    work.Context!.Advance(identity, model.Id);
                    return true;
                }).ConfigureAwait(false);
            });
            work.CheckpointTail = next;
            return Track(next);
        }).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }
}
