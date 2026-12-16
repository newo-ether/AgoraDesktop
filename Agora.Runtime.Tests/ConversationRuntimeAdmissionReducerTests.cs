using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeAdmissionReducerTests
{
    // Non-Stop cases from ConversationRuntimeAdmissionReducerTest exercise the production reducer directly.
    [Fact]
    public void SlotAcquisitionAndRunBindingBelongToTheReducer()
    {
        var owner = Identity();
        var acquired = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"), new ConversationCommand.AcquireSlot(owner));
        Assert.True(acquired.Accepted);
        Assert.Equal(new RunState.Active(owner), acquired.NewState);
        Assert.Equal(new RunEffect.SlotActivated(owner), Assert.Single(acquired.Effects));
        var bound = ConversationRuntimeReducer.Reduce(acquired.NewState, new ConversationCommand.BindRun(Identity(run: "run", pass: 2)));
        Assert.True(bound.Accepted);
        Assert.Equal(new RunState.Active(Identity(run: "run", pass: 2)), bound.NewState);
        Assert.Empty(bound.Effects);
    }

    [Fact]
    public void SendEmitsOneInputEffectAndOnlyItsExactResultBindsTheRun()
    {
        var input = Effect();
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"), new ConversationCommand.SendRequested(input));
        Assert.True(requested.Accepted);
        Assert.Equal(new RunState.Preparing(Identity(), input), requested.NewState);
        Assert.Equal(new RunEffect.PersistAcceptedInput(input), Assert.Single(requested.Effects));
        var persisted = ConversationRuntimeReducer.Reduce(requested.NewState, new ConversationCommand.InputPersisted(input));
        Assert.True(persisted.Accepted);
        Assert.Equal(new RunState.Active(input.RunIdentity()), persisted.NewState);
        Assert.Empty(persisted.Effects);
        AssertRejected(persisted.NewState, new ConversationCommand.InputPersisted(input), CommandRejection.IllegalState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OccupiedGuidanceUsesTheCurrentOwnerRatherThanTheNewSend(bool preparing)
    {
        var owner = Identity(4, preparing ? null : "current", preparing ? 0 : 2);
        RunState state = preparing
            ? new RunState.Preparing(owner, Effect(4, "current"))
            : new RunState.Active(owner);
        var later = Effect(99, "unused", effect: "guidance");
        var result = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(later));
        Assert.True(result.Accepted);
        Assert.Same(state, result.NewState);
        Assert.Equal(new RunEffect.AcceptGuidance(Effect(4, "current", owner.Pass, "guidance")), Assert.Single(result.Effects));
        var busy = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(later, directOnly: true));
        Assert.True(busy.Accepted);
        Assert.Same(state, busy.NewState);
        Assert.Equal(new RunEffect.RejectSendBusy(later), Assert.Single(busy.Effects));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingGuidancePrecedesNewIdleSendAndDirectOnlyReportsBusy(bool direct)
    {
        var idle = new RunState.Idle("c");
        var input = Effect();
        var result = ConversationRuntimeReducer.Reduce(idle, new ConversationCommand.SendRequested(input, direct, true));
        Assert.True(result.Accepted);
        Assert.Same(idle, result.NewState);
        RunEffect expected = direct ? new RunEffect.RejectSendBusy(input) : new RunEffect.DrainGuidanceFirst(input);
        Assert.Equal(expected, Assert.Single(result.Effects));
    }

    [Fact]
    public void UnboundActiveWaitsForReleaseUnlessDirectOnly()
    {
        var active = new RunState.Active(Identity());
        var input = Effect();
        var result = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.SendRequested(input));
        Assert.Same(active, result.NewState);
        Assert.Equal(new RunEffect.AwaitRunRelease(input), Assert.Single(result.Effects));
        var busy = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.SendRequested(input, true));
        Assert.Equal(new RunEffect.RejectSendBusy(input), Assert.Single(busy.Effects));
        Assert.Same(active, busy.NewState);
    }

    [Theory]
    [InlineData("other", 1L, "run", 0, "input")]
    [InlineData("C", 1L, "run", 0, "input")]
    [InlineData("c", 2L, "run", 0, "input")]
    [InlineData("c", 1L, "other", 0, "input")]
    [InlineData("c", 1L, "run", 1, "input")]
    [InlineData("c", 1L, "run", 0, "other")]
    public void StaleInputResultsAndAbandonmentCannotMutateThePreparedSend(string conversation, long owner,
        string run, int pass, string effect)
    {
        var state = new RunState.Preparing(Identity(), Effect());
        var stale = new RunEffectIdentity(conversation, owner, run, pass, effect);
        ConversationCommand[] commands = [new ConversationCommand.InputPersisted(stale),
            new ConversationCommand.InputPersistenceFailed(stale), new ConversationCommand.SendLaunchAbandoned(stale)];
        foreach (var command in commands)
            AssertRejected(state, command, CommandRejection.StaleIdentity);
    }

    [Fact]
    public void ExactAbandonmentReleasesOnceAndRejectsLateInput()
    {
        var state = new RunState.Preparing(Identity(), Effect());
        var result = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendLaunchAbandoned(Effect()));
        Assert.True(result.Accepted);
        Assert.Equal(new RunState.Idle("c"), result.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(Identity(), SlotReleaseReason.SendLaunchAbandoned), Assert.Single(result.Effects));
        AssertRejected(result.NewState, new ConversationCommand.SendLaunchAbandoned(Effect()), CommandRejection.IllegalState);
        AssertRejected(result.NewState, new ConversationCommand.InputPersisted(Effect()), CommandRejection.IllegalState);
    }

    [Fact]
    public void InputFailureIsIdempotentAndRetainsOwnershipUntilExecutionSettles()
    {
        var preparing = new RunState.Preparing(Identity(), Effect());
        var failure = new ConversationCommand.InputPersistenceFailed(Effect());
        var failed = ConversationRuntimeReducer.Reduce(preparing, failure);
        Assert.True(failed.Accepted);
        Assert.Equal(new RunState.Preparing(Identity(), Effect(), true), failed.NewState);
        Assert.Empty(failed.Effects);
        AssertRejected(failed.NewState, failure, CommandRejection.DuplicateResult);
        var settled = ConversationRuntimeReducer.Reduce(failed.NewState, new ConversationCommand.CoroutineSettled(Identity()));
        Assert.Equal(new RunState.Idle("c"), settled.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(Identity(), SlotReleaseReason.NormalCompletion), Assert.Single(settled.Effects));
        Assert.False(preparing.InputFailureReported);
    }

    [Fact]
    public void ExactDurableSuccessCanStillBindAfterFailureWasReported()
    {
        var failed = new RunState.Preparing(Identity(), Effect(), true);
        var result = ConversationRuntimeReducer.Reduce(failed, new ConversationCommand.InputPersisted(Effect()));
        Assert.True(result.Accepted);
        Assert.Equal(new RunState.Active(Identity(run: "run")), result.NewState);
        Assert.Empty(result.Effects);
    }

    [Theory]
    [InlineData(2L, "run", 4, CommandRejection.StaleIdentity)]
    [InlineData(1L, "other", 4, CommandRejection.StaleIdentity)]
    [InlineData(1L, "run", 3, CommandRejection.StaleIdentity)]
    [InlineData(1L, "run", 6, CommandRejection.StaleIdentity)]
    [InlineData(1L, "run", 4, CommandRejection.DuplicateResult)]
    public void BindingRejectsStaleOwnerRunPassAndDuplicateIdentity(long owner, string run, int pass, CommandRejection reason)
    {
        AssertRejected(new RunState.Active(Identity(run: "run", pass: 4)),
            new ConversationCommand.BindRun(Identity(owner, run, pass)), reason);
    }

    [Fact]
    public void BindingAllowsOnlyTheNextPassAndCannotOverflow()
    {
        var active = new RunState.Active(Identity(run: "run", pass: 4));
        var result = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.BindRun(Identity(run: "run", pass: 5)));
        Assert.Equal(new RunState.Active(Identity(run: "run", pass: 5)), result.NewState);
        Assert.Empty(result.Effects);
        AssertRejected(new RunState.Active(Identity(run: "run", pass: int.MaxValue)),
            new ConversationCommand.BindRun(Identity(run: "run")), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void BoundExecutionCompletionRetainsTheSlotAndRejectsDuplicateCompletionAndBinding()
    {
        var active = new RunState.Active(Identity(run: "run"));
        var command = new ConversationCommand.CoroutineSettled(active.Identity);
        var first = ConversationRuntimeReducer.Reduce(active, command);
        Assert.True(first.Accepted);
        Assert.Equal(new RunState.Active(active.Identity, true), first.NewState);
        Assert.Empty(first.Effects);
        AssertRejected(first.NewState, command, CommandRejection.DuplicateResult);
        AssertRejected(first.NewState, new ConversationCommand.BindRun(Identity(run: "run", pass: 1)), CommandRejection.IllegalState);
        Assert.False(active.CoroutineSettled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnboundExecutionSettlementReleasesWithTheExactOwner(bool preparing)
    {
        RunState state = preparing ? new RunState.Preparing(Identity(), Effect()) : new RunState.Active(Identity());
        var settled = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.CoroutineSettled(Identity()));
        Assert.Equal(new RunState.Idle("c"), settled.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(Identity(), SlotReleaseReason.NormalCompletion), Assert.Single(settled.Effects));
        AssertRejected(settled.NewState, new ConversationCommand.CoroutineSettled(Identity()), CommandRejection.IllegalState);
    }

    [Fact]
    public void IllegalStateMatrixAndRecoveryExclusionPreserveStateAndEmitNothing()
    {
        var idle = new RunState.Idle("c");
        var preparing = new RunState.Preparing(Identity(), Effect());
        var active = new RunState.Active(Identity(run: "run"));
        var snapshot = new RunRecoverySnapshot("c", "run", 0, RunStatus.Active);
        var recovering = new RunState.Recovering(snapshot, Effect());
        (RunState State, ConversationCommand Command)[] cases = [
            (preparing, new ConversationCommand.AcquireSlot(Identity(2))),
            (active, new ConversationCommand.AcquireSlot(Identity(2))),
            (recovering, new ConversationCommand.AcquireSlot(Identity())),
            (recovering, new ConversationCommand.SendRequested(Effect(), true, true)),
            (idle, new ConversationCommand.BindRun(Identity(run: "run"))),
            (preparing, new ConversationCommand.BindRun(Identity(run: "run"))),
            (idle, new ConversationCommand.CoroutineSettled(Identity())),
            (recovering, new ConversationCommand.CoroutineSettled(Identity())),
            (active, new ConversationCommand.InputPersistenceFailed(Effect())),
            (active, new ConversationCommand.SendLaunchAbandoned(Effect())),
            (preparing, new ConversationCommand.Recover(snapshot)),
            (active, new ConversationCommand.Recover(snapshot)),
            (active, new ConversationCommand.RecoveryCompleted(Effect(), true))];
        foreach (var (state, command) in cases)
            AssertRejected(state, command, CommandRejection.IllegalState);
    }

    [Fact]
    public void WrongConversationAndExecutionIdentityCannotChangeAnyAdmissionState()
    {
        RunState[] states = [new RunState.Idle("c"), new RunState.Preparing(Identity(), Effect()), new RunState.Active(Identity(run: "run"))];
        ConversationCommand[] foreign = [new ConversationCommand.AcquireSlot(new RuntimeRunIdentity("other", 1)),
            new ConversationCommand.SendRequested(new RunEffectIdentity("other", 1, "run", 0, "input")),
            new ConversationCommand.BindRun(new RuntimeRunIdentity("other", 1, "run")),
            new ConversationCommand.CoroutineSettled(new RuntimeRunIdentity("other", 1))];
        foreach (var state in states)
            foreach (var command in foreign)
                AssertRejected(state, command, CommandRejection.StaleIdentity);
        RuntimeRunIdentity[] stale = [Identity(2, "run"), Identity(run: "other"), Identity(run: "run", pass: 1)];
        foreach (var identity in stale)
            AssertRejected(states[2], new ConversationCommand.CoroutineSettled(identity), CommandRejection.StaleIdentity);
        AssertRejected(states[1], new ConversationCommand.CoroutineSettled(Identity(2)), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void ProtocolConstructorsRejectInvalidOwnershipPassAndNullValues()
    {
        Assert.Throws<ArgumentException>(() => new ConversationCommand.AcquireSlot(Identity(run: "run")));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.AcquireSlot(Identity(pass: 1)));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.BindRun(Identity()));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.SendRequested(Effect(pass: 1)));
        Assert.Throws<ArgumentException>(() => new RunState.Preparing(Identity(run: "run"), Effect()));
        Assert.Throws<ArgumentException>(() => new RunState.Preparing(Identity(pass: 1), Effect()));
        Assert.Throws<ArgumentException>(() => new RunState.Preparing(Identity(), Effect(2)));
        Assert.Throws<ArgumentException>(() => new RunState.Preparing(Identity(), Effect(pass: 1)));
        Assert.Throws<ArgumentException>(() => new RunState.Preparing(new RuntimeRunIdentity("other", 1), Effect()));
        Action[] nullValues = [() => new RunState.Preparing(null!, Effect()), () => new RunState.Preparing(Identity(), null!),
            () => new RunState.Active(null!), () => new ConversationCommand.AcquireSlot(null!),
            () => new ConversationCommand.SendRequested(null!), () => new ConversationCommand.InputPersisted(null!),
            () => new ConversationCommand.InputPersistenceFailed(null!), () => new ConversationCommand.SendLaunchAbandoned(null!),
            () => new ConversationCommand.BindRun(null!), () => new ConversationCommand.CoroutineSettled(null!),
            () => new RunEffect.SlotActivated(null!), () => new RunEffect.PersistAcceptedInput(null!),
            () => new RunEffect.AcceptGuidance(null!), () => new RunEffect.DrainGuidanceFirst(null!),
            () => new RunEffect.AwaitRunRelease(null!), () => new RunEffect.RejectSendBusy(null!),
            () => new RunEffect.ReleaseSlot(null!, SlotReleaseReason.NormalCompletion)];
        foreach (var action in nullValues)
            Assert.Throws<ArgumentNullException>(action);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunEffect.ReleaseSlot(Identity(), (SlotReleaseReason)99));
    }

    [Fact]
    public void SupportedAdmissionSequencesReplayToEqualOrderedTransitions()
    {
        static Transition[] Replay(bool durable)
        {
            ConversationCommand[] commands = durable
                ? [new ConversationCommand.SendRequested(Effect()), new ConversationCommand.InputPersisted(Effect()),
                    new ConversationCommand.CoroutineSettled(Identity(run: "run"))]
                : [new ConversationCommand.SendRequested(Effect()), new ConversationCommand.InputPersistenceFailed(Effect()),
                    new ConversationCommand.CoroutineSettled(Identity())];
            RunState state = new RunState.Idle("c");
            return commands.Select(command =>
            {
                var transition = ConversationRuntimeReducer.Reduce(state, command);
                state = transition.NewState;
                return transition;
            }).ToArray();
        }
        foreach (bool durable in new[] { false, true })
        {
            var first = Replay(durable);
            Assert.Equal(Replay(durable), first);
            Assert.All(first, transition => Assert.True(transition.Accepted));
            Assert.Equal(new RunEffect.PersistAcceptedInput(Effect()), Assert.Single(first[0].Effects));
            Assert.Empty(first[1].Effects);
            if (durable)
            {
                Assert.Equal(new RunState.Active(Identity(run: "run"), true), first[^1].NewState);
                Assert.Empty(first[^1].Effects);
            }
            else
            {
                Assert.Equal(new RunState.Idle("c"), first[^1].NewState);
                Assert.Equal(new RunEffect.ReleaseSlot(Identity(), SlotReleaseReason.NormalCompletion), Assert.Single(first[^1].Effects));
            }
        }
    }

    private static RuntimeRunIdentity Identity(long owner = 1, string? run = null, int pass = 0) => new("c", owner, run, pass);
    private static RunEffectIdentity Effect(long owner = 1, string run = "run", int pass = 0, string effect = "input") =>
        new("c", owner, run, pass, effect);

    private static void AssertRejected(RunState state, ConversationCommand command, CommandRejection reason)
    {
        var result = ConversationRuntimeReducer.Reduce(state, command);
        Assert.False(result.Accepted);
        Assert.Equal(reason, result.Rejection);
        Assert.Same(state, result.NewState);
        Assert.Empty(result.Effects);
    }
}
