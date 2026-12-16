using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeProviderReducerTests
{
    [Theory]
    [InlineData(ProviderPassResult.CompletedText)]
    [InlineData(ProviderPassResult.CompletedToolCalls)]
    [InlineData(ProviderPassResult.Truncated)]
    [InlineData(ProviderPassResult.Failed)]
    [InlineData(ProviderPassResult.Cancelled)]
    public void ExactAuthorizedResultIsAcceptedOnceWithItsOutcome(ProviderPassResult outcome)
    {
        var initial = new RunState.Active(Run());
        var request = new ConversationCommand.ProviderPassRequested(Effect());
        var started = ConversationRuntimeReducer.Reduce(initial, request);
        Assert.True(started.Accepted);
        Assert.Equal(new RunState.Active(Run(), providerPhase: Effect()), started.NewState);
        Assert.Equal(new RunEffect.StartProviderPass(Effect()), Assert.Single(started.Effects));
        Assert.Null(initial.ProviderPhase);
        Reject(started.NewState, request, CommandRejection.DuplicateResult);
        var result = new ConversationCommand.ProviderPassCompleted(Effect(), outcome);
        var completed = ConversationRuntimeReducer.Reduce(started.NewState, result);
        Assert.True(completed.Accepted);
        Assert.Equal(initial, completed.NewState);
        Assert.Equal(new RunEffect.ProviderPassAccepted(Effect(), outcome), Assert.Single(completed.Effects));
        Reject(completed.NewState, result, CommandRejection.IllegalState);
        var later = ConversationRuntimeReducer.Reduce(completed.NewState,
            new ConversationCommand.ProviderPassRequested(Effect(effect: "provider-next"))).NewState;
        Reject(later, result, CommandRejection.StaleIdentity);
        Assert.Equal(started, ConversationRuntimeReducer.Reduce(initial, request));
    }

    [Theory]
    [InlineData("other", 1L, "run", 2, "provider")]
    [InlineData("C", 1L, "run", 2, "provider")]
    [InlineData("c", 2L, "run", 2, "provider")]
    [InlineData("c", 1L, "other", 2, "provider")]
    [InlineData("c", 1L, "run", 1, "provider")]
    [InlineData("c", 1L, "run", 2, "other")]
    public void StaleComponentsCannotReplaceOrCompleteTheOutstandingPass(string conversation, long owner,
        string run, int pass, string effect)
    {
        var stale = new RunEffectIdentity(conversation, owner, run, pass, effect);
        var active = new RunState.Active(Run());
        var running = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.ProviderPassRequested(Effect())).NewState;
        Reject(running, new ConversationCommand.ProviderPassRequested(stale), CommandRejection.StaleIdentity);
        foreach (var outcome in Enum.GetValues<ProviderPassResult>())
            Reject(running, new ConversationCommand.ProviderPassCompleted(stale, outcome), CommandRejection.StaleIdentity);
        if (stale.RunIdentity() != Run())
            Reject(active, new ConversationCommand.ProviderPassRequested(stale), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void StopAndFinalizationInvalidateLateProviderOutcomes()
    {
        var running = new RunState.Active(Run(), providerPhase: Effect());
        ConversationCommand[] terminalRequests = [new ConversationCommand.StopRequested(Run(), false, true, "stop"),
            new ConversationCommand.FinalizationRequested(Effect(effect: "finalize"), RunStatus.Completed, RunEndReason.ModelCompleted, true)];
        foreach (var terminalRequest in terminalRequests)
        {
            var terminal = ConversationRuntimeReducer.Reduce(running, terminalRequest);
            Assert.True(terminal.Accepted);
            Reject(terminal.NewState, new ConversationCommand.ProviderPassRequested(Effect()), CommandRejection.IllegalState);
            foreach (var outcome in Enum.GetValues<ProviderPassResult>())
                Reject(terminal.NewState, new ConversationCommand.ProviderPassCompleted(Effect(), outcome), CommandRejection.IllegalState);
        }
    }

    [Fact]
    public void OutstandingPassBlocksBindingAndSurvivesExecutionSettlement()
    {
        var running = new RunState.Active(Run(), providerPhase: Effect());
        Reject(running, new ConversationCommand.BindRun(new RuntimeRunIdentity("c", 1, "run", 3)), CommandRejection.IllegalState);
        var settled = ConversationRuntimeReducer.Reduce(running, new ConversationCommand.CoroutineSettled(Run()));
        Assert.Equal(new RunState.Active(Run(), true, Effect()), settled.NewState);
        Assert.Empty(settled.Effects);
        Assert.False(running.CoroutineSettled);
        Reject(settled.NewState, new ConversationCommand.ProviderPassRequested(Effect()), CommandRejection.IllegalState);
        Reject(settled.NewState, new ConversationCommand.ProviderPassCompleted(Effect(), ProviderPassResult.CompletedText), CommandRejection.IllegalState);
        var finalizing = ConversationRuntimeReducer.Reduce(settled.NewState,
            new ConversationCommand.FinalizationRequested(Effect(effect: "f"), RunStatus.Failed, RunEndReason.ProviderError, false));
        Assert.True(Assert.IsType<RunState.Finalizing>(finalizing.NewState).CoroutineSettled);
        Assert.True(finalizing.Accepted);
    }

    [Fact]
    public void OnlyBoundUnsettledActiveMayAuthorizeAndOnlyRunningMayComplete()
    {
        var preparing = new RunState.Preparing(new RuntimeRunIdentity("c", 1), Effect(pass: 0));
        var snapshot = new RunRecoverySnapshot("c", "orphan", 0, RunStatus.Active);
        RunState[] illegal = [new RunState.Idle("c"), preparing,
            new RunState.Recovering(snapshot, new RunEffectIdentity("c", long.MaxValue, "orphan", 0, "recover")),
            new RunState.Stopping(Run(), "stop", false, false),
            new RunState.Finalizing(Run(), Effect(), RunStatus.Completed, RunEndReason.ModelCompleted, true, false),
            new RunState.Active(Run(), true)];
        foreach (var state in illegal)
        {
            Reject(state, new ConversationCommand.ProviderPassRequested(Effect()), CommandRejection.IllegalState);
            Reject(state, new ConversationCommand.ProviderPassCompleted(Effect(), ProviderPassResult.CompletedText), CommandRejection.IllegalState);
        }
        Reject(new RunState.Active(new RuntimeRunIdentity("c", 1)),
            new ConversationCommand.ProviderPassRequested(Effect()), CommandRejection.StaleIdentity);
        Reject(new RunState.Active(Run()), new ConversationCommand.ProviderPassCompleted(Effect(), ProviderPassResult.CompletedText), CommandRejection.IllegalState);
        var finished = ConversationRuntimeReducer.Reduce(new RunState.Active(Run(), providerPhase: Effect()),
            new ConversationCommand.ProviderPassCompleted(Effect(), ProviderPassResult.CompletedText));
        var next = ConversationRuntimeReducer.Reduce(finished.NewState, new ConversationCommand.BindRun(new RuntimeRunIdentity("c", 1, "run", 3)));
        Assert.True(next.Accepted);
    }

    [Fact]
    public void ProtocolValuesAreValidatedAndCompareByValue()
    {
        Assert.Equal(new RunState.Active(Run(), providerPhase: Effect()), new RunState.Active(Run(), providerPhase: Effect()));
        Assert.NotEqual(new RunState.Active(Run()), new RunState.Active(Run(), providerPhase: Effect()));
        Assert.Throws<ArgumentException>(() => new RunState.Active(Run(), providerPhase: Effect(pass: 3)));
        Assert.Throws<ArgumentException>(() => new RunState.Active(new RuntimeRunIdentity("c", 1), providerPhase: Effect()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationCommand.ProviderPassCompleted(Effect(), (ProviderPassResult)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunEffect.ProviderPassAccepted(Effect(), (ProviderPassResult)99));
        Action[] nulls = [() => new ConversationCommand.ProviderPassRequested(null!),
            () => new ConversationCommand.ProviderPassCompleted(null!, ProviderPassResult.Failed),
            () => new RunEffect.StartProviderPass(null!), () => new RunEffect.ProviderPassAccepted(null!, ProviderPassResult.Failed)];
        foreach (var action in nulls)
            Assert.Throws<ArgumentNullException>(action);
    }

    private static RuntimeRunIdentity Run() => new("c", 1, "run", 2);
    private static RunEffectIdentity Effect(int pass = 2, string effect = "provider") => new("c", 1, "run", pass, effect);
    private static void Reject(RunState state, ConversationCommand command, CommandRejection reason)
    {
        var result = ConversationRuntimeReducer.Reduce(state, command);
        Assert.False(result.Accepted);
        Assert.Equal(reason, result.Rejection);
        Assert.Same(state, result.NewState);
        Assert.Empty(result.Effects);
    }
}
