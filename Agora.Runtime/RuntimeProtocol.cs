namespace Agora.Runtime;

public abstract record RunState
{
    private protected RunState() { }
    public abstract string ConversationId { get; }

    public sealed record Idle : RunState
    {
        public override string ConversationId { get; }

        public Idle(string conversationId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
            ConversationId = conversationId;
        }
    }

    public sealed record Preparing : RunState
    {
        public RuntimeRunIdentity OwnerIdentity { get; }
        public RunEffectIdentity InputEffectIdentity { get; }
        public bool InputFailureReported { get; }
        public override string ConversationId => OwnerIdentity.ConversationId;

        public Preparing(RuntimeRunIdentity ownerIdentity, RunEffectIdentity inputEffectIdentity,
            bool inputFailureReported = false)
        {
            ArgumentNullException.ThrowIfNull(ownerIdentity);
            ArgumentNullException.ThrowIfNull(inputEffectIdentity);
            if (ownerIdentity.RunId is not null || ownerIdentity.Pass != 0 ||
                inputEffectIdentity.ConversationId != ownerIdentity.ConversationId ||
                inputEffectIdentity.OwnerToken != ownerIdentity.OwnerToken || inputEffectIdentity.Pass != 0)
                throw new ArgumentException("Prepared input must identify its unbound pass-zero owner.");
            OwnerIdentity = ownerIdentity;
            InputEffectIdentity = inputEffectIdentity;
            InputFailureReported = inputFailureReported;
        }
    }

    public sealed record Active : RunState
    {
        public RuntimeRunIdentity Identity { get; }
        public bool CoroutineSettled { get; }
        public RunEffectIdentity? ProviderPhase { get; }
        public RunToolPhase ToolPhase { get; }
        public override string ConversationId => Identity.ConversationId;

        public Active(RuntimeRunIdentity identity, bool coroutineSettled = false, RunEffectIdentity? providerPhase = null,
            RunToolPhase? toolPhase = null)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (providerPhase is not null && providerPhase.RunIdentity() != identity)
                throw new ArgumentException("Provider phase must identify the active bound Run.", nameof(providerPhase));
            toolPhase ??= new RunToolPhase.None();
            if (providerPhase is not null && toolPhase is not RunToolPhase.None)
                throw new ArgumentException("Provider and tool phases cannot overlap.");
            var toolIdentity = toolPhase switch
            {
                RunToolPhase.Executing executing => executing.BatchIdentity.RunIdentity(),
                RunToolPhase.Committing committing => committing.BatchIdentity.RunIdentity(),
                _ => null
            };
            if (toolIdentity is not null && toolIdentity != identity)
                throw new ArgumentException("Tool phase must identify the active bound Run.", nameof(toolPhase));
            Identity = identity;
            CoroutineSettled = coroutineSettled;
            ProviderPhase = providerPhase;
            ToolPhase = toolPhase;
        }
    }

    public sealed record Finalizing : RunState
    {
        public RuntimeRunIdentity Identity { get; }
        public RunEffectIdentity EffectIdentity { get; }
        public RunStatus Status { get; }
        public RunEndReason Reason { get; }
        public bool MarkConversationUnread { get; }
        public bool CoroutineSettled { get; }
        public bool PersistenceSettled { get; }
        public bool PersistenceFailureReported { get; }
        public override string ConversationId => Identity.ConversationId;

        public Finalizing(RuntimeRunIdentity identity, RunEffectIdentity effectIdentity, RunStatus status,
            RunEndReason reason, bool markConversationUnread, bool coroutineSettled,
            bool persistenceSettled = false, bool persistenceFailureReported = false)
        {
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(effectIdentity);
            if (identity.RunId is null || effectIdentity.RunIdentity() != identity ||
                status is not (RunStatus.Completed or RunStatus.Stopped or RunStatus.Failed) || !Enum.IsDefined(reason) ||
                (persistenceSettled && (coroutineSettled || persistenceFailureReported)))
                throw new ArgumentException("Finalization requires exact terminal identity and unsettled barriers.");
            Identity = identity;
            EffectIdentity = effectIdentity;
            Status = status;
            Reason = reason;
            MarkConversationUnread = markConversationUnread;
            CoroutineSettled = coroutineSettled;
            PersistenceSettled = persistenceSettled;
            PersistenceFailureReported = persistenceFailureReported;
        }
    }

    public sealed record Stopping : RunState
    {
        public RuntimeRunIdentity Identity { get; }
        public string? FinalizationEffectId { get; }
        public bool CoroutineSettled { get; }
        public bool PersistenceSettled { get; }
        public bool PersistenceFailureReported { get; }
        public RunEffectIdentity? ExpectedInputIdentity { get; }
        public override string ConversationId => Identity.ConversationId;

        public Stopping(RuntimeRunIdentity identity, string? finalizationEffectId, bool coroutineSettled,
            bool persistenceSettled, bool persistenceFailureReported = false, RunEffectIdentity? expectedInputIdentity = null)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (finalizationEffectId is not null)
                ArgumentException.ThrowIfNullOrWhiteSpace(finalizationEffectId);
            if ((identity.RunId is null) != (finalizationEffectId is null) ||
                (finalizationEffectId is null && !persistenceSettled) ||
                (persistenceFailureReported && (finalizationEffectId is null || persistenceSettled)) ||
                (coroutineSettled && persistenceSettled))
                throw new ArgumentException("Stop must retain its required unsettled barriers and identified finalization.");
            if (expectedInputIdentity is not null &&
                (expectedInputIdentity.ConversationId != identity.ConversationId ||
                 expectedInputIdentity.OwnerToken != identity.OwnerToken || expectedInputIdentity.Pass != 0 ||
                 identity.Pass != 0 || (identity.RunId is not null && expectedInputIdentity.RunIdentity() != identity)))
                throw new ArgumentException("Stopped input must preserve the exact prepared owner and Run.");
            Identity = identity;
            FinalizationEffectId = finalizationEffectId;
            CoroutineSettled = coroutineSettled;
            PersistenceSettled = persistenceSettled;
            PersistenceFailureReported = persistenceFailureReported;
            ExpectedInputIdentity = expectedInputIdentity;
        }
    }

    public sealed record Recovering : RunState
    {
        public RunRecoverySnapshot Snapshot { get; }
        public RunEffectIdentity EffectIdentity { get; }
        public bool FailureReported { get; }
        public override string ConversationId => Snapshot.ConversationId;

        public Recovering(RunRecoverySnapshot snapshot, RunEffectIdentity effectIdentity, bool failureReported = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(effectIdentity);
            if (snapshot.ConversationId != effectIdentity.ConversationId || snapshot.RunId != effectIdentity.RunId ||
                snapshot.Pass != effectIdentity.Pass)
                throw new ArgumentException("Recovery effect must identify the snapshot.", nameof(effectIdentity));
            Snapshot = snapshot;
            EffectIdentity = effectIdentity;
            FailureReported = failureReported;
        }
    }
}

public abstract record RunToolPhase
{
    private protected RunToolPhase() { }
    public sealed record None : RunToolPhase;

    public sealed record Executing : RunToolPhase
    {
        public RunEffectIdentity BatchIdentity { get; }
        public Executing(RunEffectIdentity batchIdentity)
        {
            ArgumentNullException.ThrowIfNull(batchIdentity);
            BatchIdentity = batchIdentity;
        }
    }

    public sealed record Committing : RunToolPhase
    {
        public RunEffectIdentity BatchIdentity { get; }
        public RunEffectIdentity CommitIdentity { get; }
        public bool FailureReported { get; }
        public Committing(RunEffectIdentity batchIdentity, RunEffectIdentity commitIdentity, bool failureReported = false)
        {
            ArgumentNullException.ThrowIfNull(batchIdentity);
            ArgumentNullException.ThrowIfNull(commitIdentity);
            if (batchIdentity.RunIdentity() != commitIdentity.RunIdentity())
                throw new ArgumentException("Tool batch and commit must identify the same Run/pass.");
            BatchIdentity = batchIdentity;
            CommitIdentity = commitIdentity;
            FailureReported = failureReported;
        }
    }
}

public abstract record ConversationCommand
{
    private protected ConversationCommand() { }
    public abstract string ConversationId { get; }
    public sealed record AcquireSlot : ConversationCommand
    {
        public RuntimeRunIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public AcquireSlot(RuntimeRunIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (identity.RunId is not null || identity.Pass != 0)
                throw new ArgumentException("Slot acquisition requires an unbound pass-zero identity.", nameof(identity));
            Identity = identity;
        }
    }

    public sealed record SendRequested : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public bool DirectOnly { get; }
        public bool HasPendingGuidance { get; }
        public override string ConversationId => Identity.ConversationId;
        public SendRequested(RunEffectIdentity identity, bool directOnly = false, bool hasPendingGuidance = false)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (identity.Pass != 0)
                throw new ArgumentException("A new Send requires pass zero.", nameof(identity));
            Identity = identity;
            DirectOnly = directOnly;
            HasPendingGuidance = hasPendingGuidance;
        }
    }

    public sealed record InputPersisted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public InputPersisted(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record InputPersistenceFailed : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public InputPersistenceFailed(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record SendLaunchAbandoned : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public SendLaunchAbandoned(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record BindRun : ConversationCommand
    {
        public RuntimeRunIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public BindRun(RuntimeRunIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (identity.RunId is null)
                throw new ArgumentException("Run binding requires a durable Run identity.", nameof(identity));
            Identity = identity;
        }
    }

    public sealed record CoroutineSettled : ConversationCommand
    {
        public RuntimeRunIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public CoroutineSettled(RuntimeRunIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ProviderPassRequested : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public ProviderPassRequested(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ProviderPassCompleted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public ProviderPassResult Result { get; }
        public override string ConversationId => Identity.ConversationId;
        public ProviderPassCompleted(RunEffectIdentity identity, ProviderPassResult result)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (!Enum.IsDefined(result))
                throw new ArgumentOutOfRangeException(nameof(result));
            Identity = identity;
            Result = result;
        }
    }

    public sealed record ToolBatchRequested : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public ToolBatchRequested(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ToolBatchCompleted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public override string ConversationId => Identity.ConversationId;
        public ToolBatchCompleted(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ToolRoundCommitted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public bool Success { get; }
        public override string ConversationId => Identity.ConversationId;
        public ToolRoundCommitted(RunEffectIdentity identity, bool success)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
            Success = success;
        }
    }

    public sealed record FinalizationRequested : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public RunStatus Status { get; }
        public RunEndReason Reason { get; }
        public bool MarkConversationUnread { get; }
        public override string ConversationId => Identity.ConversationId;
        public FinalizationRequested(RunEffectIdentity identity, RunStatus status, RunEndReason reason, bool markConversationUnread)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (status is not (RunStatus.Completed or RunStatus.Stopped or RunStatus.Failed) || !Enum.IsDefined(reason))
                throw new ArgumentException("Finalization requires a terminal status and known reason.");
            Identity = identity;
            Status = status;
            Reason = reason;
            MarkConversationUnread = markConversationUnread;
        }
    }

    public sealed record FinalizationCompleted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public bool Success { get; }
        public override string ConversationId => Identity.ConversationId;
        public FinalizationCompleted(RunEffectIdentity identity, bool success)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
            Success = success;
        }
    }

    public sealed record StopRequested : ConversationCommand
    {
        public RuntimeRunIdentity Identity { get; }
        public bool CoroutineAlreadySettled { get; }
        public bool RequiresPersistence { get; }
        public string? EffectId { get; }
        public override string ConversationId => Identity.ConversationId;
        public StopRequested(RuntimeRunIdentity identity, bool coroutineAlreadySettled, bool requiresPersistence, string? effectId)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (requiresPersistence != (effectId is not null) || requiresPersistence != (identity.RunId is not null))
                throw new ArgumentException("A durable Stop requires exactly one identified persistence effect.");
            if (effectId is not null)
                ArgumentException.ThrowIfNullOrWhiteSpace(effectId);
            Identity = identity;
            CoroutineAlreadySettled = coroutineAlreadySettled;
            RequiresPersistence = requiresPersistence;
            EffectId = effectId;
        }
    }

    public sealed record PersistenceSettled : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public bool Success { get; }
        public override string ConversationId => Identity.ConversationId;
        public PersistenceSettled(RunEffectIdentity identity, bool success)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
            Success = success;
        }
    }

    public sealed record Recover : ConversationCommand
    {
        public RunRecoverySnapshot Snapshot { get; }
        public override string ConversationId => Snapshot.ConversationId;
        public Recover(RunRecoverySnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            Snapshot = snapshot;
        }
    }

    public sealed record RecoveryCompleted : ConversationCommand
    {
        public RunEffectIdentity Identity { get; }
        public bool Success { get; }
        public override string ConversationId => Identity.ConversationId;
        public RecoveryCompleted(RunEffectIdentity identity, bool success)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
            Success = success;
        }
    }
}

public enum ProviderPassResult { CompletedText, CompletedToolCalls, Truncated, Failed, Cancelled }
public enum SlotReleaseReason { NormalCompletion, SendLaunchAbandoned, EmptyStop, StopBarriersSettled, NormalFinalizationSettled }

public abstract record RunEffect
{
    private protected RunEffect() { }
    public sealed record SlotActivated : RunEffect
    {
        public RuntimeRunIdentity Identity { get; }
        public SlotActivated(RuntimeRunIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record PersistAcceptedInput : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public PersistAcceptedInput(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record AcceptGuidance : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public AcceptGuidance(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record DrainGuidanceFirst : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public DrainGuidanceFirst(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record AwaitRunRelease : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public AwaitRunRelease(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record RejectSendBusy : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public RejectSendBusy(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ReleaseSlot : RunEffect
    {
        public RuntimeRunIdentity Identity { get; }
        public SlotReleaseReason Reason { get; }
        public ReleaseSlot(RuntimeRunIdentity identity, SlotReleaseReason reason)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (!Enum.IsDefined(reason))
                throw new ArgumentOutOfRangeException(nameof(reason));
            Identity = identity;
            Reason = reason;
        }
    }

    public sealed record StartProviderPass : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public StartProviderPass(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ProviderPassAccepted : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public ProviderPassResult Result { get; }
        public ProviderPassAccepted(RunEffectIdentity identity, ProviderPassResult result)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (!Enum.IsDefined(result))
                throw new ArgumentOutOfRangeException(nameof(result));
            Identity = identity;
            Result = result;
        }
    }

    public sealed record ExecuteToolBatch : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public ExecuteToolBatch(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record CommitToolRound : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public CommitToolRound(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ContinueProviderPass : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public ContinueProviderPass(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record ToolRoundCommitFailed : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public ToolRoundCommitFailed(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record FinalizeRun : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public RunStatus Status { get; }
        public RunEndReason Reason { get; }
        public bool MarkConversationUnread { get; }
        public FinalizeRun(RunEffectIdentity identity, RunStatus status, RunEndReason reason, bool markConversationUnread)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (status is not (RunStatus.Completed or RunStatus.Stopped or RunStatus.Failed) || !Enum.IsDefined(reason))
                throw new ArgumentException("Finalization requires a terminal status and known reason.");
            Identity = identity;
            Status = status;
            Reason = reason;
            MarkConversationUnread = markConversationUnread;
        }
    }

    public sealed record RunFinalizationFailed : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public RunFinalizationFailed(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record CancelProviderPass : RunEffect
    {
        public RuntimeRunIdentity Identity { get; }
        public CancelProviderPass(RuntimeRunIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record FinalizeStop : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public FinalizeStop(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record StopPersistenceFailed : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public StopPersistenceFailed(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }

    public sealed record RecoverDurableRun : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public RunStatus PriorStatus { get; }
        public RecoverDurableRun(RunEffectIdentity identity, RunStatus priorStatus)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (priorStatus is not (RunStatus.Active or RunStatus.Stopping))
                throw new ArgumentOutOfRangeException(nameof(priorStatus));
            Identity = identity;
            PriorStatus = priorStatus;
        }
    }

    public sealed record RunRecoveryFailed : RunEffect
    {
        public RunEffectIdentity Identity { get; }
        public RunRecoveryFailed(RunEffectIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            Identity = identity;
        }
    }
}

public enum CommandRejection { IllegalState, StaleIdentity, DuplicateResult }

// Ordered effects are copied and compared by value, not by collection reference.
public sealed class Transition : IEquatable<Transition>
{
    public RunState NewState { get; }
    public IReadOnlyList<RunEffect> Effects { get; }
    public CommandRejection? Rejection { get; }
    public bool Accepted => Rejection is null;

    public Transition(RunState newState, IEnumerable<RunEffect>? effects = null, CommandRejection? rejection = null)
    {
        ArgumentNullException.ThrowIfNull(newState);
        var snapshot = effects?.ToArray() ?? [];
        if (snapshot.Any(effect => effect is null))
            throw new ArgumentException("Effects cannot contain null.", nameof(effects));
        NewState = newState;
        Effects = Array.AsReadOnly(snapshot);
        Rejection = rejection;
    }

    public bool Equals(Transition? other) => other is not null && NewState == other.NewState &&
        Rejection == other.Rejection && Effects.SequenceEqual(other.Effects);
    public override bool Equals(object? obj) => obj is Transition other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(NewState);
        hash.Add(Rejection);
        foreach (var effect in Effects)
            hash.Add(effect);
        return hash.ToHashCode();
    }
}
