using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ToolBoundaryHandoff : Exception { }

internal sealed class RunExecution(ConversationMailbox mailbox, RunOwnership turn,
    SqliteConversationStore store, Action retireAgentGuidance)
{
    internal Action? BeforeCheckpointWrite { get; set; }

    internal event Action<StreamingCheckpointUpdate>? StreamingCheckpointPublished;

    internal void BindCommitted(AcceptedRun work, Exception? admissionError, AgentCapacity? agentSlots)
    {
        if (admissionError is not null || work.CallerCancellation.IsCancellationRequested) RequestOwnedStop(work);
        var bound = turn.Apply(new ConversationCommand.InputPersisted(work.Identity));
        var stop = bound.Effects.OfType<RunEffect.FinalizeStop>().SingleOrDefault();
        if (stop is not null) ScheduleStop(work, stop);
        else if (bound.NewState is RunState.Active active && active.Identity == work.Identity.RunIdentity())
        {
            work.Context = CreateContext(work);
            work.WorkerTask = Task.Run(async () =>
            {
                if (agentSlots != null && SqliteConversationStore.AgentParent(store.ReadChatHeader(turn.ConversationId)) is { } parent)
                    await agentSlots.EnterAsync(parent, turn.ConversationId, work.Cancellation.Token).ConfigureAwait(false);
                return await work.Worker(work.Context).ConfigureAwait(false);
            });
        }
        else throw new InvalidOperationException("Committed input lost its exact process owner.");
    }

    internal Task<ExecutionResult> RequestOwnedStop(AcceptedRun work)
    {
        if (!ReferenceEquals(turn.Current, work)) return work.Completion.Task;
        var identity = turn.State switch
        {
            RunState.Preparing preparing => preparing.OwnerIdentity,
            RunState.Active active => active.Identity,
            RunState.Stopping stopping => stopping.Identity,
            RunState.Finalizing finalizing => finalizing.Identity,
            _ => null
        };
        if (identity is null) return work.TerminalWrite ?? work.Completion.Task;
        var stopId = identity.RunId is null ? null : "stop-" + identity.OwnerToken.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var transition = turn.Apply(new ConversationCommand.StopRequested(identity,
            coroutineAlreadySettled: work.ExecutionSettled.Task.IsCompleted, requiresPersistence: identity.RunId is not null,
            effectId: stopId));
        if (transition.Effects.OfType<RunEffect.CancelProviderPass>().Any())
            work.CancelWork = work.Cancellation.CancelAsync();
        var effect = transition.Effects.OfType<RunEffect.FinalizeStop>().SingleOrDefault();
        if (effect is not null) ScheduleStop(work, effect);
        return work.TerminalWrite ?? work.Completion.Task;
    }

    private void ScheduleStop(AcceptedRun work, RunEffect.FinalizeStop effect) =>
        work.TerminalWrite = mailbox.Track(Task.Run(() => PersistStopAsync(work, effect)));

    internal async Task<ExecutionResult> ExecuteWorkerAsync(AcceptedRun work)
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
        var write = await mailbox.InvokeOwnedAsync(() =>
        {
            if (turn.State is RunState.Active && outcome is not null)
            {
                var requested = turn.Apply(new ConversationCommand.FinalizationRequested(TerminalIdentity(work),
                    outcome.Status, outcome.Reason, outcome.MarkUnread));
                var effect = requested.Effects.OfType<RunEffect.FinalizeRun>().Single();
                work.TerminalWrite = mailbox.Track(Task.Run(() => PersistOutcomeAsync(work, effect, outcome, workerError)));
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
            await mailbox.InvokeOwnedAsync(() =>
            {
                turn.Apply(new ConversationCommand.CoroutineSettled(work.CurrentIdentity.RunIdentity()));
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
        await mailbox.InvokeOwnedAsync(() => turn.Apply(new ConversationCommand.FinalizationCompleted(effect.Identity, success))).ConfigureAwait(false);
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
        await mailbox.InvokeOwnedAsync(() => turn.Apply(new ConversationCommand.PersistenceSettled(effect.Identity, success))).ConfigureAwait(false);
        await work.ExecutionSettled.Task.ConfigureAwait(false);
        await mailbox.InvokeOwnedAsync(() =>
        {
            if (success && turn.State is RunState.Idle) turn.Release(work);
            if (success && work.Processing.IsCompleted) work.Cancellation.Dispose();
            return true;
        }).ConfigureAwait(false);
        return new ExecutionResult(RunStatus.Stopped, success, failure);
    }

    private async Task<bool> PublishStreamingAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var owned = await mailbox.InvokeOwnedAsync(() =>
            ReferenceEquals(turn.Current, work) && turn.State is RunState.Active active &&
            active.Identity == work.CurrentIdentity.RunIdentity() && !active.CoroutineSettled).ConfigureAwait(false);
        if (!owned) return false;
        // Raised off the mailbox so a slow display handler never delays a run command.
        StreamingCheckpointPublished?.Invoke(new StreamingCheckpointUpdate(turn.ConversationId,
            work.CurrentModelId, status, patch));
        return true;
    }

    private async Task<bool> QueueCheckpointAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var write = await mailbox.InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(turn.Current, work) || turn.State is not RunState.Active active ||
                active.Identity != work.CurrentIdentity.RunIdentity() || active.CoroutineSettled)
                return Task.FromResult(false);
            var identity = work.CurrentIdentity;
            var modelId = work.CurrentModelId;
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                // Failure belongs to the preceding caller. Tool advancement still requires success.
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                BeforeCheckpointWrite?.Invoke();
                return store.UpdateCheckpoint(identity, modelId, status, patch, Now());
            });
            work.CheckpointTail = next;
            return mailbox.Track(next);
        }).ConfigureAwait(false);
        return await write.ConfigureAwait(false);
    }

    internal async Task<bool> RecoverAsync(RunRecoverySnapshot expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.ConversationId != turn.ConversationId) throw new ArgumentException("Recovery belongs to another conversation.");
        var operation = await mailbox.InvokeAsync(() =>
        {
            if (turn.Current is not null || mailbox.HasPending) return Task.FromResult(false);
            var transition = turn.Apply(new ConversationCommand.Recover(expected));
            var effect = transition.Effects.OfType<RunEffect.RecoverDurableRun>().SingleOrDefault();
            return effect is null ? Task.FromResult(false) : mailbox.Track(Task.Run(async () =>
            {
                bool success = false;
                Exception? failure = null;
                try { success = store.Recovery.RecoverOrphan(expected, Now()); }
                catch (Exception error) { failure = error; }
                await mailbox.InvokeOwnedAsync(() => turn.Apply(new ConversationCommand.RecoveryCompleted(effect.Identity, success))).ConfigureAwait(false);
                if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return success;
            }));
        }, cancellationToken).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    private ExecutionContext CreateContext(AcceptedRun work) => new(work.CurrentIdentity, work.CurrentModelId,
        work.Cancellation.Token, (status, patch) => QueueCheckpointAsync(work, status, patch),
        (status, patch) => PublishStreamingAsync(work, status, patch),
        command => mailbox.InvokeOwnedAsync(() => turn.Apply(command)),
        (commit, toolMessageId, roundPayload, aggregatePatch, results) =>
            ContinueToolsAsync(work, commit, toolMessageId, roundPayload, aggregatePatch, results));

    private async Task<bool> ContinueToolsAsync(AcceptedRun work, RunEffectIdentity commit, string toolMessageId,
        JsonObjectPayload roundPayload, JsonObjectPayload aggregatePatch, IReadOnlyList<StoredMessage> results)
    {
        var operation = await mailbox.InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(turn.Current, work) || turn.State is not RunState.Active active ||
                active.ToolPhase is not RunToolPhase.Committing phase || phase.CommitIdentity != commit)
                return Task.FromResult(false);
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                return await mailbox.InvokeOwnedAsync(() =>
                {
                    if (turn.State is not RunState.Active current || current.ToolPhase is not RunToolPhase.Committing pending ||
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
                        turn.Apply(new ConversationCommand.ToolRoundCommitted(commit, false));
                        throw;
                    }
                    retireAgentGuidance();
                    var completed = turn.Apply(new ConversationCommand.ToolRoundCommitted(commit, true));
                    if (!completed.Effects.OfType<RunEffect.ContinueProviderPass>().Any())
                        throw new InvalidOperationException("Committed tools lost continuation authority.");
                    var identity = new RunEffectIdentity(commit.ConversationId, commit.OwnerToken, commit.RunId,
                        checked(commit.Pass + 1), "pass-" + checked(commit.Pass + 1));
                    var bound = turn.Apply(new ConversationCommand.BindRun(identity.RunIdentity()));
                    if (bound.Rejection is not null) throw new InvalidOperationException("Committed pass could not bind.");
                    work.CurrentIdentity = identity;
                    work.CurrentModelId = model.Id;
                    work.Context!.Advance(identity, model.Id);
                    return true;
                }).ConfigureAwait(false);
            });
            work.CheckpointTail = next;
            return mailbox.Track(next);
        }).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
