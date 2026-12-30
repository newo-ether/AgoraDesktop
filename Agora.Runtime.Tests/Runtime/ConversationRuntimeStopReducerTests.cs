using Agora.Runtime;
using System.Globalization;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeStopReducerTests
{
    [Fact]
    public void SharedStopTraces()
    {
        using var reader = new StreamReader(GetType().Assembly.GetManifestResourceStream("stop-traces-v1.txt")!);
        var traces = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(traces);
        foreach (var trace in traces)
        {
            var identity = Identity();
            RunState state = BeginStop(identity);
            foreach (var step in trace.Split(' '))
            {
                var parts = step.Split(':');
                ConversationCommand command = parts[0] switch
                {
                    "execution" => new ConversationCommand.CoroutineSettled(identity),
                    "commit" or "failed" => new ConversationCommand.PersistenceSettled(Effect(identity), parts[0] == "commit"),
                    "stale" => new ConversationCommand.PersistenceSettled(Effect(identity, "old"), true),
                    _ => throw new InvalidDataException(step)
                };
                if (parts[1] is "stale" or "duplicate")
                {
                    AssertRejected(state, command, parts[1] == "stale" ? CommandRejection.StaleIdentity : CommandRejection.DuplicateResult);
                    continue;
                }
                var result = ConversationRuntimeReducer.Reduce(state, command);
                Assert.True(result.Accepted, step);
                switch (parts[1])
                {
                    case "wait": Assert.Empty(result.Effects); break;
                    case "failure": Assert.Equal(new RunEffect.StopPersistenceFailed(Effect(identity)), Assert.Single(result.Effects)); break;
                    case "release": AssertReleased(result, identity, SlotReleaseReason.StopBarriersSettled); break;
                    default: throw new InvalidDataException(step);
                }
                state = result.NewState;
                if (parts[1] != "release") Assert.IsType<RunState.Stopping>(state);
            }
            Assert.Equal(new RunState.Idle(identity.ConversationId), state);
        }
    }

    // Ported Stop and pre-bind admission cases call the production transition owner directly.
    [Fact]
    public void StopEmitsCancellationBeforeTheExactPersistenceEffect()
    {
        var identity = Identity(4, "run", 3);
        var active = new RunState.Active(identity);
        var result = ConversationRuntimeReducer.Reduce(active, Stop(identity));
        Assert.True(result.Accepted);
        Assert.Equal(new RunState.Stopping(identity, "stop", false, false), result.NewState);
        Assert.Equal<RunEffect>([new RunEffect.CancelProviderPass(identity), new RunEffect.FinalizeStop(Effect(identity))], result.Effects);
        Assert.False(active.CoroutineSettled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothBarrierOrdersReleaseExactlyOnce(bool persistenceFirst)
    {
        var identity = Identity();
        var stopping = BeginStop(identity);
        ConversationCommand persistence = new ConversationCommand.PersistenceSettled(Effect(identity), true);
        ConversationCommand execution = new ConversationCommand.CoroutineSettled(identity);
        var firstCommand = persistenceFirst ? persistence : execution;
        var secondCommand = persistenceFirst ? execution : persistence;
        var first = ConversationRuntimeReducer.Reduce(stopping, firstCommand);
        var pending = Assert.IsType<RunState.Stopping>(first.NewState);
        Assert.Equal(persistenceFirst, pending.PersistenceSettled);
        Assert.Equal(!persistenceFirst, pending.CoroutineSettled);
        Assert.Empty(first.Effects);
        AssertRejected(pending, firstCommand, CommandRejection.DuplicateResult);
        var final = ConversationRuntimeReducer.Reduce(pending, secondCommand);
        AssertReleased(final, identity, SlotReleaseReason.StopBarriersSettled);
        AssertRejected(final.NewState, secondCommand, CommandRejection.IllegalState);
        Assert.False(stopping.CoroutineSettled);
        Assert.False(stopping.PersistenceSettled);
    }

    [Theory]
    [InlineData("other", 1L, "run", 2, "stop")]
    [InlineData("C", 1L, "run", 2, "stop")]
    [InlineData("c", 2L, "run", 2, "stop")]
    [InlineData("c", 1L, "other", 2, "stop")]
    [InlineData("c", 1L, "run", 1, "stop")]
    [InlineData("c", 1L, "run", 2, "other")]
    public void EveryStalePersistenceComponentRejectsSuccessAndFailure(string conversation, long owner,
        string run, int pass, string effect)
    {
        var state = BeginStop(Identity(pass: 2));
        var stale = new RunEffectIdentity(conversation, owner, run, pass, effect);
        foreach (bool success in new[] { false, true })
            AssertRejected(state, new ConversationCommand.PersistenceSettled(stale, success), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void PersistenceFailureRetainsOwnershipAndLaterExactSuccessReleases()
    {
        var identity = Identity();
        var state = BeginStop(identity, true);
        var command = new ConversationCommand.PersistenceSettled(Effect(identity), false);
        var failed = ConversationRuntimeReducer.Reduce(state, command);
        Assert.True(failed.Accepted);
        Assert.Equal(new RunState.Stopping(identity, "stop", true, false, true), failed.NewState);
        Assert.Equal(new RunEffect.StopPersistenceFailed(Effect(identity)), Assert.Single(failed.Effects));
        AssertRejected(failed.NewState, command, CommandRejection.DuplicateResult);
        var success = ConversationRuntimeReducer.Reduce(failed.NewState, new ConversationCommand.PersistenceSettled(Effect(identity), true));
        AssertReleased(success, identity, SlotReleaseReason.StopBarriersSettled);
    }

    [Fact]
    public void ExplicitRetryRequiresUnresolvedFailureAndDoesNotRepeatCancellation()
    {
        var identity = Identity();
        var state = BeginStop(identity);
        var stop = Stop(identity);
        AssertRejected(state, stop, CommandRejection.DuplicateResult);
        var failed = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.PersistenceSettled(Effect(identity), false));
        AssertRejected(failed.NewState, Stop(identity, effect: "other"), CommandRejection.StaleIdentity);
        var retry = ConversationRuntimeReducer.Reduce(failed.NewState, stop);
        Assert.True(retry.Accepted);
        Assert.Equal(state, retry.NewState);
        Assert.Equal(new RunEffect.FinalizeStop(Effect(identity)), Assert.Single(retry.Effects));
        AssertRejected(retry.NewState, stop, CommandRejection.DuplicateResult);
        var failedAgain = ConversationRuntimeReducer.Reduce(retry.NewState, new ConversationCommand.PersistenceSettled(Effect(identity), false));
        Assert.Equal(new RunEffect.StopPersistenceFailed(Effect(identity)), Assert.Single(failedAgain.Effects));
        var succeeded = ConversationRuntimeReducer.Reduce(failedAgain.NewState, new ConversationCommand.PersistenceSettled(Effect(identity), true));
        var pending = Assert.IsType<RunState.Stopping>(succeeded.NewState);
        Assert.True(pending.PersistenceSettled);
        Assert.False(pending.PersistenceFailureReported);
        Assert.Empty(succeeded.Effects);
        AssertRejected(pending, stop, CommandRejection.DuplicateResult);
        AssertRejected(pending, new ConversationCommand.PersistenceSettled(Effect(identity), false), CommandRejection.DuplicateResult);
        AssertRejected(pending, new ConversationCommand.PersistenceSettled(Effect(identity), true), CommandRejection.DuplicateResult);
        AssertReleased(ConversationRuntimeReducer.Reduce(pending, new ConversationCommand.CoroutineSettled(identity)),
            identity, SlotReleaseReason.StopBarriersSettled);
    }

    [Fact]
    public void OldRunCompletionCannotReleaseTheNextStoppingOwner()
    {
        var first = Identity(1, "first");
        var firstResult = new ConversationCommand.PersistenceSettled(Effect(first), true);
        var idle = ConversationRuntimeReducer.Reduce(BeginStop(first, true), firstResult).NewState;
        var acquired = ConversationRuntimeReducer.Reduce(idle, new ConversationCommand.AcquireSlot(Identity(2, null))).NewState;
        var second = Identity(2, "second");
        var bound = ConversationRuntimeReducer.Reduce(acquired, new ConversationCommand.BindRun(second)).NewState;
        var stopped = ConversationRuntimeReducer.Reduce(bound, Stop(second, true)).NewState;
        AssertRejected(stopped, firstResult, CommandRejection.StaleIdentity);
        AssertRejected(stopped, new ConversationCommand.CoroutineSettled(first), CommandRejection.StaleIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnboundStopHasNoPersistenceEffectAndWaitsOnlyForExecution(bool alreadySettled)
    {
        var identity = Identity(run: null);
        var result = ConversationRuntimeReducer.Reduce(new RunState.Active(identity), Stop(identity, alreadySettled));
        Assert.True(result.Accepted);
        Assert.Equal(new RunEffect.CancelProviderPass(identity), result.Effects[0]);
        if (alreadySettled)
        {
            Assert.Equal(new RunState.Idle("c"), result.NewState);
            Assert.Equal<RunEffect>([new RunEffect.CancelProviderPass(identity),
                new RunEffect.ReleaseSlot(identity, SlotReleaseReason.EmptyStop)], result.Effects);
        }
        else
        {
            Assert.Equal(new RunState.Stopping(identity, null, false, true), result.NewState);
            Assert.Single(result.Effects);
            AssertReleased(ConversationRuntimeReducer.Reduce(result.NewState, new ConversationCommand.CoroutineSettled(identity)),
                identity, SlotReleaseReason.StopBarriersSettled);
        }
    }

    [Fact]
    public void PreBindStopAdoptsOnlyItsExactInputAndSettlesBothBarriers()
    {
        var input = new RunEffectIdentity("c", 5, "prepared", 0, "input");
        var preparing = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"), new ConversationCommand.SendRequested(input)).NewState;
        var requested = ConversationRuntimeReducer.Reduce(preparing, Stop(Identity(5, null)));
        var stopped = Assert.IsType<RunState.Stopping>(requested.NewState);
        Assert.Equal(input, stopped.ExpectedInputIdentity);
        Assert.True(stopped.PersistenceSettled);
        Assert.Equal(new RunEffect.CancelProviderPass(Identity(5, null)), Assert.Single(requested.Effects));
        AssertRejected(stopped, new ConversationCommand.BindRun(input.RunIdentity()), CommandRejection.StaleIdentity);
        var late = ConversationRuntimeReducer.Reduce(stopped, new ConversationCommand.InputPersisted(input));
        var adopted = Assert.IsType<RunState.Stopping>(late.NewState);
        Assert.Equal(input.RunIdentity(), adopted.Identity);
        Assert.Equal(input, adopted.ExpectedInputIdentity);
        Assert.False(adopted.PersistenceSettled);
        var finalization = new RunEffectIdentity("c", 5, "prepared", 0, "stop-5");
        Assert.Equal(new RunEffect.FinalizeStop(finalization), Assert.Single(late.Effects));
        AssertRejected(adopted, new ConversationCommand.InputPersisted(input), CommandRejection.DuplicateResult);
        AssertRejected(adopted, new ConversationCommand.CoroutineSettled(Identity(5, null)), CommandRejection.StaleIdentity);
        var execution = ConversationRuntimeReducer.Reduce(adopted, new ConversationCommand.CoroutineSettled(input.RunIdentity()));
        Assert.Empty(execution.Effects);
        AssertReleased(ConversationRuntimeReducer.Reduce(execution.NewState, new ConversationCommand.PersistenceSettled(finalization, true)),
            input.RunIdentity(), SlotReleaseReason.StopBarriersSettled);
    }

    [Theory]
    [InlineData("other", 1L, "run", 0, "input")]
    [InlineData("c", 2L, "run", 0, "input")]
    [InlineData("c", 1L, "other", 0, "input")]
    [InlineData("c", 1L, "run", 1, "input")]
    [InlineData("c", 1L, "run", 0, "other")]
    public void StoppedPreparedInputRetainsEveryIdentityFenceBeforeAndAfterAdoption(string conversation, long owner,
        string run, int pass, string effect)
    {
        var input = new RunEffectIdentity("c", 1, "run", 0, "input");
        var preparing = new RunState.Preparing(Identity(run: null), input);
        var stopped = ConversationRuntimeReducer.Reduce(preparing, Stop(preparing.OwnerIdentity)).NewState;
        var adopted = ConversationRuntimeReducer.Reduce(stopped, new ConversationCommand.InputPersisted(input)).NewState;
        var stale = new ConversationCommand.InputPersisted(new RunEffectIdentity(conversation, owner, run, pass, effect));
        foreach (var state in new[] { stopped, adopted })
            AssertRejected(state, stale, CommandRejection.StaleIdentity);
    }

    [Fact]
    public void GenericLateBindingCannotBeReplacedByAnUnrequestedInputResult()
    {
        var unbound = Identity(9, null);
        var stopped = ConversationRuntimeReducer.Reduce(new RunState.Active(unbound), Stop(unbound)).NewState;
        var durable = Identity(9, "replacement");
        AssertRejected(stopped, new ConversationCommand.InputPersisted(Effect(durable)), CommandRejection.StaleIdentity);
        AssertRejected(stopped, new ConversationCommand.BindRun(Identity(8, "other")), CommandRejection.StaleIdentity);
        var bound = ConversationRuntimeReducer.Reduce(stopped, new ConversationCommand.BindRun(durable));
        Assert.Equal(new RunState.Stopping(durable, "stop-9", false, false), bound.NewState);
        Assert.Equal(new RunEffect.FinalizeStop(Effect(durable, "stop-9")), Assert.Single(bound.Effects));
        AssertRejected(bound.NewState, new ConversationCommand.BindRun(durable), CommandRejection.DuplicateResult);
        AssertRejected(bound.NewState, new ConversationCommand.BindRun(Identity(9, "replacement", 1)), CommandRejection.StaleIdentity);
        var released = ConversationRuntimeReducer.Reduce(stopped, new ConversationCommand.CoroutineSettled(unbound));
        AssertRejected(released.NewState, new ConversationCommand.BindRun(durable), CommandRejection.IllegalState);
    }

    [Fact]
    public void StoppingSendWaitsForReleaseAndCannotCreateOrRecoverAnotherRun()
    {
        var state = BeginStop(Identity());
        var input = new RunEffectIdentity("c", 99, "unused", 0, "send");
        var waiting = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(input));
        Assert.Same(state, waiting.NewState);
        Assert.Equal(new RunEffect.AwaitRunRelease(input), Assert.Single(waiting.Effects));
        var busy = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.SendRequested(input, true));
        Assert.Same(state, busy.NewState);
        Assert.Equal(new RunEffect.RejectSendBusy(input), Assert.Single(busy.Effects));
        ConversationCommand[] illegal = [new ConversationCommand.AcquireSlot(Identity(2, null)),
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "orphan", 0, RunStatus.Active)),
            new ConversationCommand.InputPersistenceFailed(input), new ConversationCommand.SendLaunchAbandoned(input)];
        foreach (var command in illegal)
            AssertRejected(state, command, CommandRejection.IllegalState);
        var idle = new RunState.Idle("c");
        var recovering = ConversationRuntimeReducer.Reduce(idle,
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "orphan", 0, RunStatus.Active))).NewState;
        AssertRejected(idle, Stop(Identity()), CommandRejection.IllegalState);
        AssertRejected(recovering, Stop(Identity()), CommandRejection.IllegalState);
        AssertRejected(new RunState.Active(Identity()), new ConversationCommand.PersistenceSettled(Effect(Identity()), true),
            CommandRejection.IllegalState);
        AssertRejected(state, Stop(Identity(2)), CommandRejection.StaleIdentity);
        AssertRejected(state, new ConversationCommand.CoroutineSettled(Identity(pass: 1)), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void LateFinalizationIdUsesInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var unbound = Identity(123, null);
            var state = ConversationRuntimeReducer.Reduce(new RunState.Active(unbound), Stop(unbound)).NewState;
            var result = ConversationRuntimeReducer.Reduce(state, new ConversationCommand.BindRun(Identity(123)));
            Assert.Equal("stop-123", Assert.IsType<RunEffect.FinalizeStop>(Assert.Single(result.Effects)).Identity.EffectId);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void StopProtocolRejectsInvalidBarriersEffectsAndInputOwnership()
    {
        var bound = Identity();
        var unbound = Identity(run: null);
        Assert.Throws<ArgumentException>(() => new ConversationCommand.StopRequested(bound, false, false, null));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.StopRequested(unbound, false, true, "stop"));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.StopRequested(bound, false, true, null));
        Assert.Throws<ArgumentException>(() => new ConversationCommand.StopRequested(bound, false, true, " "));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(bound, "stop", true, true));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(bound, null, false, true));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(unbound, "stop", false, false));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(unbound, null, false, false));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(bound, "stop", false, true, true));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(unbound, null, false, true, true));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(bound, " ", false, false));
        RunEffectIdentity[] wrongInput = [Effect(Identity(2), "input"), Effect(Identity(pass: 1), "input"),
            new RunEffectIdentity("other", 1, "run", 0, "input")];
        foreach (var input in wrongInput)
            Assert.Throws<ArgumentException>(() => new RunState.Stopping(unbound, null, false, true, expectedInputIdentity: input));
        Assert.Throws<ArgumentException>(() => new RunState.Stopping(bound, "stop", false, false,
            expectedInputIdentity: Effect(Identity(run: "other"), "input")));
        Action[] nullValues = [() => new RunState.Stopping(null!, null, false, true),
            () => new ConversationCommand.StopRequested(null!, false, false, null),
            () => new ConversationCommand.PersistenceSettled(null!, true), () => new RunEffect.CancelProviderPass(null!),
            () => new RunEffect.FinalizeStop(null!), () => new RunEffect.StopPersistenceFailed(null!)];
        foreach (var action in nullValues)
            Assert.Throws<ArgumentNullException>(action);
    }

    private static RuntimeRunIdentity Identity(long owner = 1, string? run = "run", int pass = 0) => new("c", owner, run, pass);
    private static RunEffectIdentity Effect(RuntimeRunIdentity identity, string effect = "stop") =>
        new(identity.ConversationId, identity.OwnerToken, identity.RunId!, identity.Pass, effect);
    private static ConversationCommand.StopRequested Stop(RuntimeRunIdentity identity, bool settled = false, string effect = "stop") =>
        new(identity, settled, identity.RunId is not null, identity.RunId is null ? null : effect);
    private static RunState.Stopping BeginStop(RuntimeRunIdentity identity, bool settled = false) =>
        Assert.IsType<RunState.Stopping>(ConversationRuntimeReducer.Reduce(new RunState.Active(identity), Stop(identity, settled)).NewState);

    private static void AssertReleased(Transition result, RuntimeRunIdentity identity, SlotReleaseReason reason)
    {
        Assert.True(result.Accepted);
        Assert.Equal(new RunState.Idle(identity.ConversationId), result.NewState);
        Assert.Equal(new RunEffect.ReleaseSlot(identity, reason), Assert.Single(result.Effects));
    }

    private static void AssertRejected(RunState state, ConversationCommand command, CommandRejection reason)
    {
        var result = ConversationRuntimeReducer.Reduce(state, command);
        Assert.False(result.Accepted);
        Assert.Equal(reason, result.Rejection);
        Assert.Same(state, result.NewState);
        Assert.Empty(result.Effects);
    }
}
