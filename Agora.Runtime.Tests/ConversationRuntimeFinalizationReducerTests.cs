using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeFinalizationReducerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NaturalCompletionReleasesOnlyAfterBothBarriersInEitherOrder(bool persistenceFirst)
    {
        var run = Run();
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Active(run), Request());
        Assert.True(requested.Accepted);
        Assert.Equal(new RunEffect.FinalizeRun(Effect(), RunStatus.Completed, RunEndReason.ModelCompleted, true),
            Assert.Single(requested.Effects));
        ConversationCommand persistence = new ConversationCommand.FinalizationCompleted(Effect(), true);
        ConversationCommand execution = new ConversationCommand.CoroutineSettled(run);
        var first = persistenceFirst ? persistence : execution;
        var second = persistenceFirst ? execution : persistence;
        var pending = ConversationRuntimeReducer.Reduce(requested.NewState, first);
        var state = Assert.IsType<RunState.Finalizing>(pending.NewState);
        Assert.Equal(persistenceFirst, state.PersistenceSettled);
        Assert.Equal(!persistenceFirst, state.CoroutineSettled);
        Assert.Empty(pending.Effects);
        Reject(state, first, CommandRejection.DuplicateResult);
        Released(ConversationRuntimeReducer.Reduce(state, second));
    }

    [Theory]
    [InlineData(RunStatus.Completed, RunEndReason.ModelCompleted)]
    [InlineData(RunStatus.Failed, RunEndReason.ProviderError)]
    [InlineData(RunStatus.Stopped, RunEndReason.UserStopped)]
    public void TerminalStatusReasonAndUnreadIntentSurviveBothBarriers(RunStatus status, RunEndReason reason)
    {
        var request = new ConversationCommand.FinalizationRequested(Effect(), status, reason, false);
        var result = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), request);
        var state = Assert.IsType<RunState.Finalizing>(result.NewState);
        Assert.Equal(status, state.Status);
        Assert.Equal(reason, state.Reason);
        Assert.False(state.MarkConversationUnread);
        Assert.Equal(new RunEffect.FinalizeRun(Effect(), status, reason, false), Assert.Single(result.Effects));
    }

    [Fact]
    public void FailureRetainsOwnershipAndOnlyUnresolvedFailurePermitsStopRecovery()
    {
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), Request()).NewState;
        var failure = new ConversationCommand.FinalizationCompleted(Effect(), false);
        var failed = ConversationRuntimeReducer.Reduce(requested, failure);
        Assert.Equal(new RunEffect.RunFinalizationFailed(Effect()), Assert.Single(failed.Effects));
        Assert.True(Assert.IsType<RunState.Finalizing>(failed.NewState).PersistenceFailureReported);
        Reject(failed.NewState, failure, CommandRejection.DuplicateResult);
        var execution = ConversationRuntimeReducer.Reduce(failed.NewState, new ConversationCommand.CoroutineSettled(Run()));
        Assert.Empty(execution.Effects);
        var stop = new ConversationCommand.StopRequested(Run(), false, true, "stop");
        var recovery = ConversationRuntimeReducer.Reduce(execution.NewState, stop);
        var stopping = Assert.IsType<RunState.Stopping>(recovery.NewState);
        Assert.True(stopping.CoroutineSettled);
        Assert.Equal<RunEffect>([new RunEffect.CancelProviderPass(Run()),
            new RunEffect.FinalizeStop(new RunEffectIdentity("c", 1, "run", 2, "stop"))], recovery.Effects);
        var settled = ConversationRuntimeReducer.Reduce(stopping,
            new ConversationCommand.PersistenceSettled(new RunEffectIdentity("c", 1, "run", 2, "stop"), true));
        Assert.Equal(new RunState.Idle("c"), settled.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(Run(), SlotReleaseReason.StopBarriersSettled), Assert.Single(settled.Effects));
        Reject(recovery.NewState, new ConversationCommand.FinalizationCompleted(Effect(), true), CommandRejection.IllegalState);
    }

    [Fact]
    public void SuccessAfterFailureClearsLatchAndForbidsStopTakeover()
    {
        var initial = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), Request()).NewState;
        var failed = ConversationRuntimeReducer.Reduce(initial, new ConversationCommand.FinalizationCompleted(Effect(), false)).NewState;
        var success = ConversationRuntimeReducer.Reduce(failed, new ConversationCommand.FinalizationCompleted(Effect(), true));
        var pending = Assert.IsType<RunState.Finalizing>(success.NewState);
        Assert.True(pending.PersistenceSettled);
        Assert.False(pending.PersistenceFailureReported);
        Assert.Empty(success.Effects);
        Reject(pending, new ConversationCommand.StopRequested(Run(), false, true, "stop"), CommandRejection.IllegalState);
        Reject(pending, new ConversationCommand.FinalizationCompleted(Effect(), false), CommandRejection.DuplicateResult);
        Released(ConversationRuntimeReducer.Reduce(pending, new ConversationCommand.CoroutineSettled(Run())));
    }

    [Fact]
    public void ExecutionBeforeFinalizationAndBeforeStopNeverLosesTheSettledBarrier()
    {
        var active = new RunState.Active(Run());
        var settled = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.CoroutineSettled(Run())).NewState;
        Assert.True(Assert.IsType<RunState.Active>(settled).CoroutineSettled);
        var finalizing = ConversationRuntimeReducer.Reduce(settled, Request()).NewState;
        Assert.True(Assert.IsType<RunState.Finalizing>(finalizing).CoroutineSettled);
        Released(ConversationRuntimeReducer.Reduce(finalizing, new ConversationCommand.FinalizationCompleted(Effect(), true)));
        var stopping = ConversationRuntimeReducer.Reduce(settled,
            new ConversationCommand.StopRequested(Run(), false, true, "stop")).NewState;
        Assert.True(Assert.IsType<RunState.Stopping>(stopping).CoroutineSettled);
        Assert.False(active.CoroutineSettled);
    }

    [Fact]
    public void FirstAcceptedTerminalOwnerExcludesItsCompetitor()
    {
        var active = new RunState.Active(Run());
        var stop = new ConversationCommand.StopRequested(Run(), false, true, "stop");
        var finalizing = ConversationRuntimeReducer.Reduce(active, Request()).NewState;
        Reject(finalizing, stop, CommandRejection.IllegalState);
        Reject(finalizing, Request(), CommandRejection.IllegalState);
        var stopping = ConversationRuntimeReducer.Reduce(active, stop).NewState;
        Reject(stopping, Request(), CommandRejection.IllegalState);
    }

    [Theory]
    [InlineData("other", 1L, "run", 2, "finalize")]
    [InlineData("C", 1L, "run", 2, "finalize")]
    [InlineData("c", 2L, "run", 2, "finalize")]
    [InlineData("c", 1L, "other", 2, "finalize")]
    [InlineData("c", 1L, "run", 1, "finalize")]
    [InlineData("c", 1L, "run", 2, "other")]
    public void StaleFinalizationComponentsCannotSettleOrFailTheCurrentOwner(string conversation, long owner,
        string run, int pass, string effect)
    {
        var stale = new RunEffectIdentity(conversation, owner, run, pass, effect);
        var state = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), Request()).NewState;
        foreach (bool success in new[] { false, true })
            Reject(state, new ConversationCommand.FinalizationCompleted(stale, success), CommandRejection.StaleIdentity);
        if (stale.RunIdentity() != Run())
        {
            Reject(new RunState.Active(Run()), new ConversationCommand.FinalizationRequested(stale,
                RunStatus.Completed, RunEndReason.ModelCompleted, true), CommandRejection.StaleIdentity);
            Reject(state, new ConversationCommand.CoroutineSettled(stale.RunIdentity()), CommandRejection.StaleIdentity);
        }
    }

    [Fact]
    public void FinalizingSendsWaitAndRecoveryOrBindingCannotBypassTerminalOwnership()
    {
        var state = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), Request()).NewState;
        var input = new RunEffectIdentity("c", 9, "later", 0, "input");
        var waiting = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(input));
        Assert.Same(state, waiting.NewState);
        Assert.Equal(new RunEffect.AwaitRunRelease(input), Assert.Single(waiting.Effects));
        var busy = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(input, true));
        Assert.Equal(new RunEffect.RejectSendBusy(input), Assert.Single(busy.Effects));
        ConversationCommand[] commands = [new ConversationCommand.BindRun(Run()),
            new ConversationCommand.AcquireSlot(new RuntimeRunIdentity("c", 2)),
            new ConversationCommand.InputPersisted(input),
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "orphan", 0, RunStatus.Active))];
        foreach (var command in commands)
            Reject(state, command, CommandRejection.IllegalState);
        var idle = new RunState.Idle("c");
        Reject(idle, Request(), CommandRejection.IllegalState);
        Reject(idle, new ConversationCommand.FinalizationCompleted(Effect(), true), CommandRejection.IllegalState);
        Reject(new RunState.Active(new RuntimeRunIdentity("c", 1)), Request(), CommandRejection.StaleIdentity);
    }

    [Theory]
    [InlineData(RunStatus.Active)]
    [InlineData(RunStatus.Stopping)]
    [InlineData((RunStatus)99)]
    public void NonterminalAndUnknownStatusesCannotConstructFinalization(RunStatus status)
    {
        Assert.Throws<ArgumentException>(() => new ConversationCommand.FinalizationRequested(Effect(), status, RunEndReason.ModelCompleted, true));
        Assert.Throws<ArgumentException>(() => new RunEffect.FinalizeRun(Effect(), status, RunEndReason.ModelCompleted, true));
        Assert.Throws<ArgumentException>(() => new RunState.Finalizing(Run(), Effect(), status, RunEndReason.ModelCompleted, true, false));
    }

    [Fact]
    public void ProtocolGuardsRejectInvalidIdentityBarriersReasonsAndNulls()
    {
        Assert.Throws<ArgumentException>(() => new RunState.Finalizing(new RuntimeRunIdentity("c", 1), Effect(),
            RunStatus.Completed, RunEndReason.ModelCompleted, true, false));
        Assert.Throws<ArgumentException>(() => new RunState.Finalizing(Run(), new RunEffectIdentity("c", 2, "run", 2, "f"),
            RunStatus.Completed, RunEndReason.ModelCompleted, true, false));
        Assert.Throws<ArgumentException>(() => new RunState.Finalizing(Run(), Effect(), RunStatus.Completed,
            RunEndReason.ModelCompleted, true, true, true));
        Assert.Throws<ArgumentException>(() => new RunState.Finalizing(Run(), Effect(), RunStatus.Completed,
            RunEndReason.ModelCompleted, true, false, true, true));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.FinalizationRequested(Effect(), RunStatus.Completed, (RunEndReason)99, true));
        Assert.Throws<ArgumentException>(() => new RunEffect.FinalizeRun(Effect(), RunStatus.Completed, (RunEndReason)99, true));
        Action[] nulls = [() => new RunState.Finalizing(null!, Effect(), RunStatus.Completed, RunEndReason.ModelCompleted, true, false),
            () => new RunState.Finalizing(Run(), null!, RunStatus.Completed, RunEndReason.ModelCompleted, true, false),
            () => new ConversationCommand.FinalizationRequested(null!, RunStatus.Completed, RunEndReason.ModelCompleted, true),
            () => new ConversationCommand.FinalizationCompleted(null!, true),
            () => new RunEffect.FinalizeRun(null!, RunStatus.Completed, RunEndReason.ModelCompleted, true),
            () => new RunEffect.RunFinalizationFailed(null!)];
        foreach (var action in nulls)
            Assert.Throws<ArgumentNullException>(action);
    }

    private static RuntimeRunIdentity Run() => new("c", 1, "run", 2);
    private static RunEffectIdentity Effect() => new("c", 1, "run", 2, "finalize");
    private static ConversationCommand.FinalizationRequested Request() => new(Effect(), RunStatus.Completed, RunEndReason.ModelCompleted, true);
    private static void Released(Transition result)
    {
        Assert.True(result.Accepted);
        Assert.Equal(new RunState.Idle("c"), result.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(Run(), SlotReleaseReason.NormalFinalizationSettled), Assert.Single(result.Effects));
    }
    private static void Reject(RunState state, ConversationCommand command, CommandRejection reason)
    {
        var result = ConversationRuntimeReducer.Reduce(state, command);
        Assert.False(result.Accepted);
        Assert.Equal(reason, result.Rejection);
        Assert.Same(state, result.NewState);
        Assert.Empty(result.Effects);
    }
}
