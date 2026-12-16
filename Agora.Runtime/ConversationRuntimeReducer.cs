using System.Globalization;

namespace Agora.Runtime;

// The sole transition authority for the ported lifecycle slices. It performs no I/O.
public static class ConversationRuntimeReducer
{
    private const long RecoveryOwnerToken = long.MaxValue;

    public static Transition Reduce(RunState state, ConversationCommand command)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(command);
        if (state.ConversationId != command.ConversationId)
            return Reject(state, CommandRejection.StaleIdentity);
        return command switch
        {
            ConversationCommand.Recover request => RequestRecovery(state, request),
            ConversationCommand.RecoveryCompleted result => CompleteRecovery(state, result),
            ConversationCommand.AcquireSlot request => state is RunState.Idle
                ? new Transition(new RunState.Active(request.Identity), [new RunEffect.SlotActivated(request.Identity)])
                : Reject(state, CommandRejection.IllegalState),
            ConversationCommand.SendRequested request => RequestSend(state, request),
            ConversationCommand.InputPersisted result => CompleteInput(state, result),
            ConversationCommand.InputPersistenceFailed result => FailInput(state, result),
            ConversationCommand.SendLaunchAbandoned result => AbandonSend(state, result),
            ConversationCommand.BindRun request => BindRun(state, request),
            ConversationCommand.CoroutineSettled result => SettleCoroutine(state, result),
            ConversationCommand.StopRequested request => RequestStop(state, request),
            ConversationCommand.PersistenceSettled result => SettlePersistence(state, result),
            ConversationCommand.ProviderPassRequested request => RequestProviderPass(state, request),
            ConversationCommand.ProviderPassCompleted result => CompleteProviderPass(state, result),
            ConversationCommand.ToolBatchRequested request => RequestToolBatch(state, request),
            ConversationCommand.ToolBatchCompleted result => CompleteToolBatch(state, result),
            ConversationCommand.ToolRoundCommitted result => CommitToolRound(state, result),
            ConversationCommand.FinalizationRequested request => RequestFinalization(state, request),
            ConversationCommand.FinalizationCompleted result => CompleteFinalization(state, result),
            _ => Reject(state, CommandRejection.IllegalState)
        };
    }

    private static Transition RequestRecovery(RunState state, ConversationCommand.Recover command)
    {
        if (state is RunState.Recovering recovering)
            return Reject(state, recovering.Snapshot == command.Snapshot
                ? CommandRejection.DuplicateResult : CommandRejection.StaleIdentity);
        if (state is not RunState.Idle)
            return Reject(state, CommandRejection.IllegalState);
        var snapshot = command.Snapshot;
        var effectId = "recover-" + snapshot.RunId + "-" + snapshot.Pass.ToString(CultureInfo.InvariantCulture);
        var identity = new RunEffectIdentity(snapshot.ConversationId, RecoveryOwnerToken, snapshot.RunId,
            snapshot.Pass, effectId);
        return new Transition(new RunState.Recovering(snapshot, identity),
            [new RunEffect.RecoverDurableRun(identity, snapshot.Status)]);
    }

    private static Transition CompleteRecovery(RunState state, ConversationCommand.RecoveryCompleted command)
    {
        if (state is not RunState.Recovering recovering)
            return Reject(state, CommandRejection.IllegalState);
        if (recovering.EffectIdentity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (command.Success)
            return new Transition(new RunState.Idle(recovering.ConversationId));
        if (recovering.FailureReported)
            return Reject(state, CommandRejection.DuplicateResult);
        return new Transition(new RunState.Recovering(recovering.Snapshot, recovering.EffectIdentity, true),
            [new RunEffect.RunRecoveryFailed(command.Identity)]);
    }

    private static Transition RequestSend(RunState state, ConversationCommand.SendRequested command)
    {
        if (state is RunState.Recovering)
            return Reject(state, CommandRejection.IllegalState);
        var input = command.Identity;
        if (state is RunState.Idle)
        {
            if (command.HasPendingGuidance)
                return new Transition(state, [command.DirectOnly
                    ? new RunEffect.RejectSendBusy(input) : new RunEffect.DrainGuidanceFirst(input)]);
            return new Transition(new RunState.Preparing(new RuntimeRunIdentity(input.ConversationId, input.OwnerToken), input),
                [new RunEffect.PersistAcceptedInput(input)]);
        }
        if (command.DirectOnly)
            return new Transition(state, [new RunEffect.RejectSendBusy(input)]);
        if (state is RunState.Stopping or RunState.Finalizing)
            return new Transition(state, [new RunEffect.AwaitRunRelease(input)]);
        if (state is RunState.Preparing preparing)
            return new Transition(state, [new RunEffect.AcceptGuidance(new RunEffectIdentity(state.ConversationId,
                preparing.OwnerIdentity.OwnerToken, preparing.InputEffectIdentity.RunId, 0, input.EffectId))]);
        if (state is RunState.Active active)
            return active.Identity.RunId is null
                ? new Transition(state, [new RunEffect.AwaitRunRelease(input)])
                : new Transition(state, [new RunEffect.AcceptGuidance(new RunEffectIdentity(state.ConversationId,
                    active.Identity.OwnerToken, active.Identity.RunId, active.Identity.Pass, input.EffectId))]);
        return Reject(state, CommandRejection.IllegalState);
    }

    private static Transition CompleteInput(RunState state, ConversationCommand.InputPersisted command)
    {
        if (state is RunState.Stopping stopping)
        {
            if (stopping.ExpectedInputIdentity != command.Identity)
                return Reject(state, CommandRejection.StaleIdentity);
            return BindStoppedRun(stopping, command.Identity.RunIdentity());
        }
        if (state is not RunState.Preparing preparing)
            return Reject(state, CommandRejection.IllegalState);
        return preparing.InputEffectIdentity == command.Identity
            ? new Transition(new RunState.Active(command.Identity.RunIdentity()))
            : Reject(state, CommandRejection.StaleIdentity);
    }

    private static Transition FailInput(RunState state, ConversationCommand.InputPersistenceFailed command)
    {
        if (state is not RunState.Preparing preparing)
            return Reject(state, CommandRejection.IllegalState);
        if (preparing.InputEffectIdentity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (preparing.InputFailureReported)
            return Reject(state, CommandRejection.DuplicateResult);
        return new Transition(new RunState.Preparing(preparing.OwnerIdentity, preparing.InputEffectIdentity, true));
    }

    private static Transition AbandonSend(RunState state, ConversationCommand.SendLaunchAbandoned command)
    {
        if (state is not RunState.Preparing preparing)
            return Reject(state, CommandRejection.IllegalState);
        return preparing.InputEffectIdentity == command.Identity
            ? Release(preparing.OwnerIdentity, SlotReleaseReason.SendLaunchAbandoned)
            : Reject(state, CommandRejection.StaleIdentity);
    }

    private static Transition BindRun(RunState state, ConversationCommand.BindRun command)
    {
        if (state is RunState.Stopping stopping)
            return stopping.ExpectedInputIdentity is not null
                ? Reject(state, CommandRejection.StaleIdentity) : BindStoppedRun(stopping, command.Identity);
        if (state is not RunState.Active active || active.CoroutineSettled ||
            active.ProviderPhase is not null || active.ToolPhase is not RunToolPhase.None)
            return Reject(state, CommandRejection.IllegalState);
        var current = active.Identity;
        var bound = command.Identity;
        if (current.OwnerToken != bound.OwnerToken ||
            (current.RunId is not null && current.RunId != bound.RunId) || bound.Pass < current.Pass)
            return Reject(state, CommandRejection.StaleIdentity);
        if (current == bound)
            return Reject(state, CommandRejection.DuplicateResult);
        if (current.RunId is not null && (long)bound.Pass != (long)current.Pass + 1)
            return Reject(state, CommandRejection.StaleIdentity);
        return new Transition(new RunState.Active(bound));
    }

    private static Transition SettleCoroutine(RunState state, ConversationCommand.CoroutineSettled command)
    {
        if (state is RunState.Finalizing finalizing)
        {
            if (finalizing.Identity != command.Identity)
                return Reject(state, CommandRejection.StaleIdentity);
            if (finalizing.CoroutineSettled)
                return Reject(state, CommandRejection.DuplicateResult);
            return finalizing.PersistenceSettled
                ? Release(finalizing.Identity, SlotReleaseReason.NormalFinalizationSettled)
                : new Transition(new RunState.Finalizing(finalizing.Identity, finalizing.EffectIdentity, finalizing.Status,
                    finalizing.Reason, finalizing.MarkConversationUnread, true, false, finalizing.PersistenceFailureReported));
        }
        if (state is RunState.Stopping stopping)
        {
            if (stopping.Identity != command.Identity)
                return Reject(state, CommandRejection.StaleIdentity);
            if (stopping.CoroutineSettled)
                return Reject(state, CommandRejection.DuplicateResult);
            return stopping.PersistenceSettled
                ? Release(stopping.Identity, SlotReleaseReason.StopBarriersSettled)
                : new Transition(new RunState.Stopping(stopping.Identity, stopping.FinalizationEffectId, true, false,
                    stopping.PersistenceFailureReported, stopping.ExpectedInputIdentity));
        }
        if (state is RunState.Preparing preparing)
            return preparing.OwnerIdentity == command.Identity
                ? Release(preparing.OwnerIdentity, SlotReleaseReason.NormalCompletion)
                : Reject(state, CommandRejection.StaleIdentity);
        if (state is not RunState.Active active)
            return Reject(state, CommandRejection.IllegalState);
        if (active.Identity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (active.CoroutineSettled)
            return Reject(state, CommandRejection.DuplicateResult);
        // Execution completion cannot release a bound Run without durable terminal settlement.
        return active.Identity.RunId is null
            ? Release(active.Identity, SlotReleaseReason.NormalCompletion)
            : new Transition(new RunState.Active(active.Identity, true, active.ProviderPhase, active.ToolPhase));
    }

    private static Transition RequestProviderPass(RunState state, ConversationCommand.ProviderPassRequested command)
    {
        if (state is not RunState.Active active || active.CoroutineSettled)
            return Reject(state, CommandRejection.IllegalState);
        if (active.Identity != command.Identity.RunIdentity())
            return Reject(state, CommandRejection.StaleIdentity);
        if (active.ToolPhase is not RunToolPhase.None)
            return Reject(state, CommandRejection.IllegalState);
        if (active.ProviderPhase is not null)
            return Reject(state, active.ProviderPhase == command.Identity
                ? CommandRejection.DuplicateResult : CommandRejection.StaleIdentity);
        return new Transition(new RunState.Active(active.Identity, providerPhase: command.Identity),
            [new RunEffect.StartProviderPass(command.Identity)]);
    }

    private static Transition CompleteProviderPass(RunState state, ConversationCommand.ProviderPassCompleted command)
    {
        if (state is not RunState.Active active || active.CoroutineSettled || active.ProviderPhase is null)
            return Reject(state, CommandRejection.IllegalState);
        if (active.ProviderPhase != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        return new Transition(new RunState.Active(active.Identity),
            [new RunEffect.ProviderPassAccepted(command.Identity, command.Result)]);
    }

    private static Transition RequestToolBatch(RunState state, ConversationCommand.ToolBatchRequested command)
    {
        if (state is not RunState.Active active || active.CoroutineSettled || active.ProviderPhase is not null)
            return Reject(state, CommandRejection.IllegalState);
        if (active.Identity != command.Identity.RunIdentity())
            return Reject(state, CommandRejection.StaleIdentity);
        var batch = DerivedIdentity(command.Identity, "tool-batch");
        var pending = active.ToolPhase switch
        {
            RunToolPhase.Executing executing => executing.BatchIdentity,
            RunToolPhase.Committing committing => committing.BatchIdentity,
            _ => null
        };
        if (pending is not null)
            return Reject(state, pending == batch ? CommandRejection.DuplicateResult : CommandRejection.StaleIdentity);
        return new Transition(new RunState.Active(active.Identity, toolPhase: new RunToolPhase.Executing(batch)),
            [new RunEffect.ExecuteToolBatch(batch)]);
    }

    private static Transition CompleteToolBatch(RunState state, ConversationCommand.ToolBatchCompleted command)
    {
        if (state is not RunState.Active active || active.CoroutineSettled || active.ToolPhase is RunToolPhase.None)
            return Reject(state, CommandRejection.IllegalState);
        if (active.ToolPhase is RunToolPhase.Committing committing)
            return Reject(state, committing.BatchIdentity == command.Identity
                ? CommandRejection.DuplicateResult : CommandRejection.StaleIdentity);
        var executing = (RunToolPhase.Executing)active.ToolPhase;
        if (executing.BatchIdentity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        var commit = DerivedIdentity(command.Identity, "tool-round");
        return new Transition(new RunState.Active(active.Identity,
            toolPhase: new RunToolPhase.Committing(command.Identity, commit)), [new RunEffect.CommitToolRound(commit)]);
    }

    private static Transition CommitToolRound(RunState state, ConversationCommand.ToolRoundCommitted command)
    {
        if (state is not RunState.Active active || active.CoroutineSettled ||
            active.ToolPhase is not RunToolPhase.Committing committing)
            return Reject(state, CommandRejection.IllegalState);
        if (committing.CommitIdentity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (!command.Success)
        {
            if (committing.FailureReported)
                return Reject(state, CommandRejection.DuplicateResult);
            return new Transition(new RunState.Active(active.Identity,
                toolPhase: new RunToolPhase.Committing(committing.BatchIdentity, committing.CommitIdentity, true)),
                [new RunEffect.ToolRoundCommitFailed(command.Identity)]);
        }
        return new Transition(new RunState.Active(active.Identity), [new RunEffect.ContinueProviderPass(command.Identity)]);
    }

    private static RunEffectIdentity DerivedIdentity(RunEffectIdentity identity, string prefix) =>
        new(identity.ConversationId, identity.OwnerToken, identity.RunId, identity.Pass, prefix + "-" + identity.EffectId);

    private static Transition RequestFinalization(RunState state, ConversationCommand.FinalizationRequested command)
    {
        if (state is not RunState.Active active)
            return Reject(state, CommandRejection.IllegalState);
        if (active.Identity != command.Identity.RunIdentity())
            return Reject(state, CommandRejection.StaleIdentity);
        return new Transition(new RunState.Finalizing(active.Identity, command.Identity, command.Status, command.Reason,
            command.MarkConversationUnread, active.CoroutineSettled),
            [new RunEffect.FinalizeRun(command.Identity, command.Status, command.Reason, command.MarkConversationUnread)]);
    }

    private static Transition CompleteFinalization(RunState state, ConversationCommand.FinalizationCompleted command)
    {
        if (state is not RunState.Finalizing finalizing)
            return Reject(state, CommandRejection.IllegalState);
        if (finalizing.EffectIdentity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (finalizing.PersistenceSettled)
            return Reject(state, CommandRejection.DuplicateResult);
        if (!command.Success)
        {
            if (finalizing.PersistenceFailureReported)
                return Reject(state, CommandRejection.DuplicateResult);
            return new Transition(new RunState.Finalizing(finalizing.Identity, finalizing.EffectIdentity, finalizing.Status,
                finalizing.Reason, finalizing.MarkConversationUnread, finalizing.CoroutineSettled, false, true),
                [new RunEffect.RunFinalizationFailed(command.Identity)]);
        }
        return finalizing.CoroutineSettled
            ? Release(finalizing.Identity, SlotReleaseReason.NormalFinalizationSettled)
            : new Transition(new RunState.Finalizing(finalizing.Identity, finalizing.EffectIdentity, finalizing.Status,
                finalizing.Reason, finalizing.MarkConversationUnread, false, true));
    }

    private static Transition RequestStop(RunState state, ConversationCommand.StopRequested command)
    {
        if (state is RunState.Finalizing terminal && !terminal.PersistenceFailureReported)
            return Reject(state, CommandRejection.IllegalState);
        if (state is RunState.Stopping stopping)
        {
            if (stopping.Identity != command.Identity || stopping.FinalizationEffectId != command.EffectId)
                return Reject(state, CommandRejection.StaleIdentity);
            if (stopping.PersistenceSettled || !stopping.PersistenceFailureReported)
                return Reject(state, CommandRejection.DuplicateResult);
            var effect = StopEffectIdentity(stopping.Identity, stopping.FinalizationEffectId!);
            return new Transition(new RunState.Stopping(stopping.Identity, stopping.FinalizationEffectId,
                stopping.CoroutineSettled, false, expectedInputIdentity: stopping.ExpectedInputIdentity),
                [new RunEffect.FinalizeStop(effect)]);
        }
        var identity = state switch
        {
            RunState.Preparing preparing => preparing.OwnerIdentity,
            RunState.Active active => active.Identity,
            RunState.Finalizing finalizing => finalizing.Identity,
            _ => null
        };
        if (identity is null)
            return Reject(state, CommandRejection.IllegalState);
        if (identity != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        var effects = new List<RunEffect> { new RunEffect.CancelProviderPass(identity) };
        if (command.EffectId is not null)
            effects.Add(new RunEffect.FinalizeStop(StopEffectIdentity(identity, command.EffectId)));
        if (command.CoroutineAlreadySettled && !command.RequiresPersistence)
        {
            effects.Add(new RunEffect.ReleaseSlot(identity, SlotReleaseReason.EmptyStop));
            return new Transition(new RunState.Idle(state.ConversationId), effects);
        }
        var expectedInput = (state as RunState.Preparing)?.InputEffectIdentity;
        var executionSettled = command.CoroutineAlreadySettled || state is RunState.Active { CoroutineSettled: true }
            or RunState.Finalizing { CoroutineSettled: true };
        return new Transition(new RunState.Stopping(identity, command.EffectId, executionSettled,
            !command.RequiresPersistence, expectedInputIdentity: expectedInput), effects);
    }

    private static Transition BindStoppedRun(RunState.Stopping stopping, RuntimeRunIdentity identity)
    {
        if (stopping.Identity.RunId is not null)
            return Reject(stopping, stopping.Identity == identity
                ? CommandRejection.DuplicateResult : CommandRejection.StaleIdentity);
        if (stopping.Identity.OwnerToken != identity.OwnerToken)
            return Reject(stopping, CommandRejection.StaleIdentity);
        var effectId = "stop-" + identity.OwnerToken.ToString(CultureInfo.InvariantCulture);
        return new Transition(new RunState.Stopping(identity, effectId, stopping.CoroutineSettled, false,
            expectedInputIdentity: stopping.ExpectedInputIdentity),
            [new RunEffect.FinalizeStop(StopEffectIdentity(identity, effectId))]);
    }

    private static Transition SettlePersistence(RunState state, ConversationCommand.PersistenceSettled command)
    {
        if (state is not RunState.Stopping stopping)
            return Reject(state, CommandRejection.IllegalState);
        if (stopping.FinalizationEffectId is null ||
            StopEffectIdentity(stopping.Identity, stopping.FinalizationEffectId) != command.Identity)
            return Reject(state, CommandRejection.StaleIdentity);
        if (stopping.PersistenceSettled)
            return Reject(state, CommandRejection.DuplicateResult);
        if (!command.Success)
        {
            if (stopping.PersistenceFailureReported)
                return Reject(state, CommandRejection.DuplicateResult);
            return new Transition(new RunState.Stopping(stopping.Identity, stopping.FinalizationEffectId,
                stopping.CoroutineSettled, false, true, stopping.ExpectedInputIdentity),
                [new RunEffect.StopPersistenceFailed(command.Identity)]);
        }
        // Success resolves the failure latch even when execution is still pending.
        return stopping.CoroutineSettled
            ? Release(stopping.Identity, SlotReleaseReason.StopBarriersSettled)
            : new Transition(new RunState.Stopping(stopping.Identity, stopping.FinalizationEffectId, false, true,
                expectedInputIdentity: stopping.ExpectedInputIdentity));
    }

    private static RunEffectIdentity StopEffectIdentity(RuntimeRunIdentity identity, string effectId) =>
        new(identity.ConversationId, identity.OwnerToken,
            identity.RunId ?? throw new ArgumentException("Stop finalization requires a bound Run."), identity.Pass, effectId);

    private static Transition Release(RuntimeRunIdentity identity, SlotReleaseReason reason) =>
        new(new RunState.Idle(identity.ConversationId), [new RunEffect.ReleaseSlot(identity, reason)]);

    private static Transition Reject(RunState state, CommandRejection reason) => new(state, rejection: reason);
}
