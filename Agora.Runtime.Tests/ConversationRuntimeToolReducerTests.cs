using System.Globalization;
using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeToolReducerTests
{
    [Fact]
    public void ToolBatchMustCommitBeforeExactlyOneContinuation()
    {
        var initial = new RunState.Active(Run());
        var started = ConversationRuntimeReducer.Reduce(initial, new ConversationCommand.ToolBatchRequested(Provider()));
        Assert.True(started.Accepted);
        Assert.Equal(new RunState.Active(Run(), toolPhase: new RunToolPhase.Executing(Batch())), started.NewState);
        Assert.Equal(new RunEffect.ExecuteToolBatch(Batch()), Assert.Single(started.Effects));
        Reject(started.NewState, new ConversationCommand.ToolRoundCommitted(Commit(), true), CommandRejection.IllegalState);
        var completed = ConversationRuntimeReducer.Reduce(started.NewState, new ConversationCommand.ToolBatchCompleted(Batch()));
        Assert.True(completed.Accepted);
        Assert.Equal(new RunState.Active(Run(), toolPhase: new RunToolPhase.Committing(Batch(), Commit())), completed.NewState);
        Assert.Equal(new RunEffect.CommitToolRound(Commit()), Assert.Single(completed.Effects));
        Reject(completed.NewState, new ConversationCommand.ToolBatchCompleted(Batch()), CommandRejection.DuplicateResult);
        var committed = ConversationRuntimeReducer.Reduce(completed.NewState, new ConversationCommand.ToolRoundCommitted(Commit(), true));
        Assert.True(committed.Accepted);
        Assert.Equal(initial, committed.NewState);
        Assert.Equal(new RunEffect.ContinueProviderPass(Commit()), Assert.Single(committed.Effects));
        Reject(committed.NewState, new ConversationCommand.ToolRoundCommitted(Commit(), true), CommandRejection.IllegalState);
        Assert.IsType<RunToolPhase.None>(initial.ToolPhase);
    }

    [Fact]
    public void FailureRetainsCommitReportsOnceAndLaterSuccessMayContinue()
    {
        var committing = Committing();
        var failure = new ConversationCommand.ToolRoundCommitted(Commit(), false);
        var failed = ConversationRuntimeReducer.Reduce(committing, failure);
        Assert.Equal(new RunEffect.ToolRoundCommitFailed(Commit()), Assert.Single(failed.Effects));
        Assert.True(Assert.IsType<RunToolPhase.Committing>(Assert.IsType<RunState.Active>(failed.NewState).ToolPhase).FailureReported);
        Reject(failed.NewState, failure, CommandRejection.DuplicateResult);
        Reject(failed.NewState, new ConversationCommand.ToolBatchRequested(Provider()), CommandRejection.DuplicateResult);
        Reject(failed.NewState, new ConversationCommand.ToolBatchCompleted(Batch()), CommandRejection.DuplicateResult);
        var success = ConversationRuntimeReducer.Reduce(failed.NewState, new ConversationCommand.ToolRoundCommitted(Commit(), true));
        Assert.Equal(new RunState.Active(Run()), success.NewState);
        Assert.Equal(new RunEffect.ContinueProviderPass(Commit()), Assert.Single(success.Effects));
        Reject(success.NewState, failure, CommandRejection.IllegalState);
    }

    [Theory]
    [InlineData("other", 1L, "run", 2, "provider")]
    [InlineData("C", 1L, "run", 2, "provider")]
    [InlineData("c", 2L, "run", 2, "provider")]
    [InlineData("c", 1L, "other", 2, "provider")]
    [InlineData("c", 1L, "run", 3, "provider")]
    [InlineData("c", 1L, "run", 2, "other")]
    public void EveryStaleComponentIsFencedInExecutingAndCommitting(string conversation, long owner,
        string run, int pass, string effect)
    {
        var provider = new RunEffectIdentity(conversation, owner, run, pass, effect);
        var batch = new RunEffectIdentity(conversation, owner, run, pass, "tool-batch-" + effect);
        var commit = new RunEffectIdentity(conversation, owner, run, pass, "tool-round-tool-batch-" + effect);
        foreach (var state in new[] { Executing(), Committing() })
        {
            Reject(state, new ConversationCommand.ToolBatchRequested(provider), CommandRejection.StaleIdentity);
            Reject(state, new ConversationCommand.ToolBatchCompleted(batch), CommandRejection.StaleIdentity);
        }
        foreach (bool success in new[] { false, true })
            Reject(Committing(), new ConversationCommand.ToolRoundCommitted(commit, success), CommandRejection.StaleIdentity);
        if (provider.RunIdentity() != Run())
            Reject(new RunState.Active(Run()), new ConversationCommand.ToolBatchRequested(provider), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void OldToolCallbacksCannotAdvanceANewerBatch()
    {
        var finished = ConversationRuntimeReducer.Reduce(Committing(), new ConversationCommand.ToolRoundCommitted(Commit(), true));
        var laterProvider = new RunEffectIdentity("c", 1, "run", 2, "next-provider");
        var next = ConversationRuntimeReducer.Reduce(finished.NewState, new ConversationCommand.ToolBatchRequested(laterProvider));
        Assert.True(next.Accepted);
        Reject(next.NewState, new ConversationCommand.ToolBatchCompleted(Batch()), CommandRejection.StaleIdentity);
        Reject(next.NewState, new ConversationCommand.ToolBatchRequested(Provider()), CommandRejection.StaleIdentity);
        var laterBatch = Assert.IsType<RunEffect.ExecuteToolBatch>(Assert.Single(next.Effects)).Identity;
        var committing = ConversationRuntimeReducer.Reduce(next.NewState, new ConversationCommand.ToolBatchCompleted(laterBatch));
        foreach (bool success in new[] { false, true })
            Reject(committing.NewState, new ConversationCommand.ToolRoundCommitted(Commit(), success), CommandRejection.StaleIdentity);
    }

    [Fact]
    public void ProviderToolAndBindingPhasesCannotOverlap()
    {
        var providerRunning = new RunState.Active(Run(), providerPhase: Provider());
        Reject(providerRunning, new ConversationCommand.ToolBatchRequested(Provider()), CommandRejection.IllegalState);
        Reject(providerRunning, new ConversationCommand.ToolBatchCompleted(Batch()), CommandRejection.IllegalState);
        foreach (var state in new[] { Executing(), Committing() })
        {
            Reject(state, new ConversationCommand.ProviderPassRequested(Provider()), CommandRejection.IllegalState);
            Reject(state, new ConversationCommand.ProviderPassCompleted(Provider(), ProviderPassResult.CompletedToolCalls), CommandRejection.IllegalState);
            Reject(state, new ConversationCommand.BindRun(new RuntimeRunIdentity("c", 1, "run", 3)), CommandRejection.IllegalState);
            Reject(state, new ConversationCommand.ToolBatchRequested(Provider()), CommandRejection.DuplicateResult);
        }
        var completed = ConversationRuntimeReducer.Reduce(Committing(), new ConversationCommand.ToolRoundCommitted(Commit(), true)).NewState;
        Assert.True(ConversationRuntimeReducer.Reduce(completed, new ConversationCommand.ProviderPassRequested(Provider())).Accepted);
        Assert.True(ConversationRuntimeReducer.Reduce(completed, new ConversationCommand.BindRun(new RuntimeRunIdentity("c", 1, "run", 3))).Accepted);
    }

    [Fact]
    public void StopFinalizationAndExecutionSettlementInvalidateLateToolCallbacks()
    {
        foreach (var active in new[] { Executing(), Committing() })
        {
            ConversationCommand[] terminals = [new ConversationCommand.StopRequested(Run(), false, true, "stop"),
                new ConversationCommand.FinalizationRequested(Provider(), RunStatus.Failed, RunEndReason.ProviderError, false)];
            foreach (var command in terminals)
            {
                var terminal = ConversationRuntimeReducer.Reduce(active, command);
                Assert.True(terminal.Accepted);
                RejectAllToolCommands(terminal.NewState);
            }
            var settled = ConversationRuntimeReducer.Reduce(active, new ConversationCommand.CoroutineSettled(Run()));
            var pending = Assert.IsType<RunState.Active>(settled.NewState);
            Assert.True(pending.CoroutineSettled);
            Assert.Equal(active.ToolPhase, pending.ToolPhase);
            Assert.Empty(settled.Effects);
            RejectAllToolCommands(pending);
        }
    }

    [Fact]
    public void IdlePreparingRecoveringAndUnboundOwnersCannotRunToolWork()
    {
        var snapshot = new RunRecoverySnapshot("c", "orphan", 0, RunStatus.Active);
        RunState[] states = [new RunState.Idle("c"),
            new RunState.Preparing(new RuntimeRunIdentity("c", 1), new RunEffectIdentity("c", 1, "run", 0, "input")),
            new RunState.Recovering(snapshot, new RunEffectIdentity("c", 1, "orphan", 0, "recovery"))];
        foreach (var state in states)
            RejectAllToolCommands(state);
        Reject(new RunState.Active(new RuntimeRunIdentity("c", 1)), new ConversationCommand.ToolBatchRequested(Provider()), CommandRejection.StaleIdentity);
        Reject(new RunState.Active(Run()), new ConversationCommand.ToolBatchCompleted(Batch()), CommandRejection.IllegalState);
        Reject(new RunState.Active(Run()), new ConversationCommand.ToolRoundCommitted(Commit(), true), CommandRejection.IllegalState);
    }

    [Fact]
    public void ProtocolGuardsRejectPhaseOverlapWrongRunAndNulls()
    {
        Assert.Throws<ArgumentException>(() => new RunState.Active(Run(), providerPhase: Provider(), toolPhase: new RunToolPhase.Executing(Batch())));
        Assert.Throws<ArgumentException>(() => new RunState.Active(new RuntimeRunIdentity("c", 2, "run", 2), toolPhase: new RunToolPhase.Executing(Batch())));
        Assert.Throws<ArgumentException>(() => new RunState.Active(new RuntimeRunIdentity("c", 1), toolPhase: new RunToolPhase.Executing(Batch())));
        Assert.Throws<ArgumentException>(() => new RunToolPhase.Committing(Batch(), new RunEffectIdentity("c", 1, "run", 3, "commit")));
        Assert.Throws<ArgumentException>(() => new RunState.Active(new RuntimeRunIdentity("c", 1, "other", 2),
            toolPhase: new RunToolPhase.Committing(Batch(), Commit())));
        Assert.NotEqual(new RunToolPhase.Committing(Batch(), Commit()), new RunToolPhase.Committing(Batch(), Commit(), true));
        Assert.Equal(Committing(), Committing());
        Action[] nulls = [() => new RunToolPhase.Executing(null!), () => new RunToolPhase.Committing(null!, Commit()),
            () => new RunToolPhase.Committing(Batch(), null!), () => new ConversationCommand.ToolBatchRequested(null!),
            () => new ConversationCommand.ToolBatchCompleted(null!), () => new ConversationCommand.ToolRoundCommitted(null!, true),
            () => new RunEffect.ExecuteToolBatch(null!), () => new RunEffect.CommitToolRound(null!),
            () => new RunEffect.ContinueProviderPass(null!), () => new RunEffect.ToolRoundCommitFailed(null!)];
        foreach (var action in nulls)
            Assert.Throws<ArgumentNullException>(action);
    }

    [Fact]
    public void FullSupportedSendProviderToolFinalizationSequenceReplaysWithOrderedEffects()
    {
        var run = new RuntimeRunIdentity("c", 1, "run");
        var input = new RunEffectIdentity("c", 1, "run", 0, "input");
        var provider = new RunEffectIdentity("c", 1, "run", 0, "provider");
        var batch = new RunEffectIdentity("c", 1, "run", 0, "tool-batch-provider");
        var commit = new RunEffectIdentity("c", 1, "run", 0, "tool-round-tool-batch-provider");
        var final = new RunEffectIdentity("c", 1, "run", 0, "final");
        ConversationCommand[] commands = [new ConversationCommand.SendRequested(input), new ConversationCommand.InputPersisted(input),
            new ConversationCommand.ProviderPassRequested(provider), new ConversationCommand.ProviderPassCompleted(provider, ProviderPassResult.CompletedToolCalls),
            new ConversationCommand.ToolBatchRequested(provider), new ConversationCommand.ToolBatchCompleted(batch),
            new ConversationCommand.ToolRoundCommitted(commit, true), new ConversationCommand.ProviderPassRequested(provider),
            new ConversationCommand.ProviderPassCompleted(provider, ProviderPassResult.CompletedText),
            new ConversationCommand.FinalizationRequested(final, RunStatus.Completed, RunEndReason.ModelCompleted, true),
            new ConversationCommand.FinalizationCompleted(final, true), new ConversationCommand.CoroutineSettled(run)];
        RunEffect[][] expected = [[new RunEffect.PersistAcceptedInput(input)], [], [new RunEffect.StartProviderPass(provider)],
            [new RunEffect.ProviderPassAccepted(provider, ProviderPassResult.CompletedToolCalls)], [new RunEffect.ExecuteToolBatch(batch)],
            [new RunEffect.CommitToolRound(commit)], [new RunEffect.ContinueProviderPass(commit)], [new RunEffect.StartProviderPass(provider)],
            [new RunEffect.ProviderPassAccepted(provider, ProviderPassResult.CompletedText)],
            [new RunEffect.FinalizeRun(final, RunStatus.Completed, RunEndReason.ModelCompleted, true)], [],
            [new RunEffect.ReleaseSlot(run, SlotReleaseReason.NormalFinalizationSettled)]];
        RunState first = new RunState.Idle("c"), second = new RunState.Idle("c");
        for (int i = 0; i < commands.Length; i++)
        {
            var a = ConversationRuntimeReducer.Reduce(first, commands[i]);
            var b = ConversationRuntimeReducer.Reduce(second, commands[i]);
            Assert.True(a.Accepted);
            Assert.Equal(a, b);
            Assert.Equal<RunEffect>(expected[i], a.Effects);
            first = a.NewState;
            second = b.NewState;
        }
        Assert.Equal(new RunState.Idle("c"), first);
    }

    [Fact]
    public void DerivedEffectNamesAreStableAcrossCulturesAndPreserveTheSourceId()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "ar-SA", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var started = ConversationRuntimeReducer.Reduce(new RunState.Active(Run()), new ConversationCommand.ToolBatchRequested(Provider()));
                Assert.Equal(Batch(), Assert.IsType<RunEffect.ExecuteToolBatch>(Assert.Single(started.Effects)).Identity);
                var completed = ConversationRuntimeReducer.Reduce(started.NewState, new ConversationCommand.ToolBatchCompleted(Batch()));
                Assert.Equal(Commit(), Assert.IsType<RunEffect.CommitToolRound>(Assert.Single(completed.Effects)).Identity);
            }
        }
        finally { CultureInfo.CurrentCulture = prior; }
    }

    private static RuntimeRunIdentity Run() => new("c", 1, "run", 2);
    private static RunEffectIdentity Provider() => new("c", 1, "run", 2, "provider");
    private static RunEffectIdentity Batch() => new("c", 1, "run", 2, "tool-batch-provider");
    private static RunEffectIdentity Commit() => new("c", 1, "run", 2, "tool-round-tool-batch-provider");
    private static RunState.Active Executing() => new(Run(), toolPhase: new RunToolPhase.Executing(Batch()));
    private static RunState.Active Committing() => new(Run(), toolPhase: new RunToolPhase.Committing(Batch(), Commit()));
    private static void RejectAllToolCommands(RunState state)
    {
        ConversationCommand[] commands = [new ConversationCommand.ToolBatchRequested(Provider()),
            new ConversationCommand.ToolBatchCompleted(Batch()), new ConversationCommand.ToolRoundCommitted(Commit(), false),
            new ConversationCommand.ToolRoundCommitted(Commit(), true)];
        foreach (var command in commands)
            Reject(state, command, CommandRejection.IllegalState);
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
