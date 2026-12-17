using Agora.Runtime;
using System.Globalization;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeRecoveryReducerTests
{
    // Ported from ConversationRuntimeRecoveryReducerTest; effects remain descriptions, not transactions.
    [Theory]
    [InlineData(RunStatus.Active)]
    [InlineData(RunStatus.Stopping)]
    public void LiveSnapshotProducesOneDeterministicRecoveryEffect(RunStatus status)
    {
        var snapshot = new RunRecoverySnapshot("conversation", "orphaned-run", 4, status);
        var first = ConversationRuntimeReducer.Reduce(new RunState.Idle("conversation"),
            new ConversationCommand.Recover(snapshot));
        var replay = ConversationRuntimeReducer.Reduce(new RunState.Idle("conversation"),
            new ConversationCommand.Recover(new RunRecoverySnapshot("conversation", "orphaned-run", 4, status)));
        Assert.Equal(first, replay);
        Assert.True(first.Accepted);
        var effect = Assert.IsType<RunEffect.RecoverDurableRun>(Assert.Single(first.Effects));
        Assert.Equal(new RunEffectIdentity("conversation", long.MaxValue, "orphaned-run", 4,
            "recover-orphaned-run-4"), effect.Identity);
        Assert.Equal(status, effect.PriorStatus);
        Assert.Equal(new RunState.Recovering(snapshot, effect.Identity), first.NewState);
    }

    [Fact]
    public void FailedRecoveryRetainsOwnershipAndExactSuccessAloneReleasesIt()
    {
        var snapshot = new RunRecoverySnapshot("conversation", "run", 2, RunStatus.Active);
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Idle("conversation"),
            new ConversationCommand.Recover(snapshot));
        var recovering = Assert.IsType<RunState.Recovering>(requested.NewState);
        var duplicate = ConversationRuntimeReducer.Reduce(recovering, new ConversationCommand.Recover(snapshot));
        Assert.Equal(CommandRejection.DuplicateResult, duplicate.Rejection);
        Assert.Same(recovering, duplicate.NewState);
        Assert.Empty(duplicate.Effects);
        var failure = new ConversationCommand.RecoveryCompleted(recovering.EffectIdentity, false);
        var failed = ConversationRuntimeReducer.Reduce(recovering, failure);
        Assert.True(failed.Accepted);
        Assert.Equal(new RunState.Recovering(snapshot, recovering.EffectIdentity, true), failed.NewState);
        Assert.Equal(new RunEffect.RunRecoveryFailed(recovering.EffectIdentity), Assert.Single(failed.Effects));
        var repeated = ConversationRuntimeReducer.Reduce(failed.NewState, failure);
        Assert.Equal(CommandRejection.DuplicateResult, repeated.Rejection);
        Assert.Same(failed.NewState, repeated.NewState);
        Assert.Empty(repeated.Effects);
        var success = new ConversationCommand.RecoveryCompleted(recovering.EffectIdentity, true);
        var recovered = ConversationRuntimeReducer.Reduce(failed.NewState, success);
        Assert.True(recovered.Accepted);
        Assert.Equal(new RunState.Idle("conversation"), recovered.NewState);
        Assert.Empty(recovered.Effects);
        var late = ConversationRuntimeReducer.Reduce(recovered.NewState, success);
        Assert.Equal(CommandRejection.IllegalState, late.Rejection);
        Assert.Same(recovered.NewState, late.NewState);
        Assert.Empty(late.Effects);
    }

    [Theory]
    [InlineData("other", long.MaxValue, "run", 2, "recover-run-2")]
    [InlineData("c", 1L, "run", 2, "recover-run-2")]
    [InlineData("c", long.MaxValue, "other", 2, "recover-run-2")]
    [InlineData("c", long.MaxValue, "run", 1, "recover-run-2")]
    [InlineData("c", long.MaxValue, "run", 2, "other")]
    [InlineData("C", long.MaxValue, "run", 2, "recover-run-2")]
    public void EveryStaleIdentityComponentRejectsWithoutMutation(string conversation, long token,
        string run, int pass, string effect)
    {
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"),
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "run", 2, RunStatus.Active)));
        foreach (bool success in new[] { false, true })
        {
            var stale = ConversationRuntimeReducer.Reduce(requested.NewState,
                new ConversationCommand.RecoveryCompleted(new RunEffectIdentity(conversation, token, run, pass, effect), success));
            Assert.False(stale.Accepted);
            Assert.Equal(CommandRejection.StaleIdentity, stale.Rejection);
            Assert.Same(requested.NewState, stale.NewState);
            Assert.Empty(stale.Effects);
        }
    }

    [Theory]
    [InlineData("other", "run", 2, RunStatus.Active)]
    [InlineData("c", "other", 2, RunStatus.Active)]
    [InlineData("c", "run", 3, RunStatus.Active)]
    [InlineData("c", "run", 2, RunStatus.Stopping)]
    public void DifferentRecoverySnapshotCannotReplaceTheOccupiedOwner(string conversation, string run,
        int pass, RunStatus status)
    {
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"),
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "run", 2, RunStatus.Active)));
        var stale = ConversationRuntimeReducer.Reduce(requested.NewState,
            new ConversationCommand.Recover(new RunRecoverySnapshot(conversation, run, pass, status)));
        Assert.Equal(CommandRejection.StaleIdentity, stale.Rejection);
        Assert.Same(requested.NewState, stale.NewState);
        Assert.Empty(stale.Effects);
    }

    [Fact]
    public void AnotherConversationCannotBeAdmittedToIdle()
    {
        var idle = new RunState.Idle("c");
        var rejected = ConversationRuntimeReducer.Reduce(idle,
            new ConversationCommand.Recover(new RunRecoverySnapshot("other", "run", 0, RunStatus.Active)));
        Assert.Equal(CommandRejection.StaleIdentity, rejected.Rejection);
        Assert.Same(idle, rejected.NewState);
        Assert.Empty(rejected.Effects);
    }

    [Fact]
    public void EffectIdentityIsIndependentOfCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var result = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"),
                new ConversationCommand.Recover(new RunRecoverySnapshot("c", "run", 123, RunStatus.Stopping)));
            var effect = Assert.IsType<RunEffect.RecoverDurableRun>(Assert.Single(result.Effects));
            Assert.Equal("recover-run-123", effect.Identity.EffectId);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ExactSuccessCanSettleWithoutPriorFailure()
    {
        var requested = ConversationRuntimeReducer.Reduce(new RunState.Idle("c"),
            new ConversationCommand.Recover(new RunRecoverySnapshot("c", "run", 0, RunStatus.Active)));
        var recovering = Assert.IsType<RunState.Recovering>(requested.NewState);
        var result = ConversationRuntimeReducer.Reduce(recovering,
            new ConversationCommand.RecoveryCompleted(recovering.EffectIdentity, true));
        Assert.Equal(new RunState.Idle("c"), result.NewState);
        Assert.True(result.Accepted);
        Assert.Empty(result.Effects);
    }
}
