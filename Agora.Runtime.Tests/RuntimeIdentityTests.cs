using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class RuntimeIdentityTests
{
    [Fact]
    public void EqualIdentitiesCompareAllFieldsAndPreserveUntrimmedValues()
    {
        var identity = new RunEffectIdentity(" conversation ", 7, " run ", 3, " effect ");
        Assert.Equal(new RunEffectIdentity(" conversation ", 7, " run ", 3, " effect "), identity);
        Assert.Equal(new RuntimeRunIdentity(" conversation ", 7, " run ", 3), identity.RunIdentity());
        Assert.NotEqual(new RuntimeRunIdentity("conversation", 7, " run ", 3), identity.RunIdentity());
        Assert.Null(new RuntimeRunIdentity("conversation", 1).RunId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void BlankIdentityFieldsAreRejected(string? blank)
    {
        Assert.ThrowsAny<ArgumentException>(() => new RuntimeRunIdentity(blank!, 1));
        Assert.ThrowsAny<ArgumentException>(() => new RunEffectIdentity(blank!, 1, "run", 0, "effect"));
        Assert.ThrowsAny<ArgumentException>(() => new RunEffectIdentity("c", 1, blank!, 0, "effect"));
        Assert.ThrowsAny<ArgumentException>(() => new RunEffectIdentity("c", 1, "run", 0, blank!));
        Assert.ThrowsAny<ArgumentException>(() => new RunRecoverySnapshot(blank!, "run", 0, RunStatus.Active));
        Assert.ThrowsAny<ArgumentException>(() => new RunRecoverySnapshot("c", blank!, 0, RunStatus.Active));
        Assert.ThrowsAny<ArgumentException>(() => new RunState.Idle(blank!));
        if (blank is not null)
            Assert.Throws<ArgumentException>(() => new RuntimeRunIdentity("c", 1, blank));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveOwnerTokensAreRejected(long token)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeRunIdentity("c", token));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunEffectIdentity("c", token, "run", 0, "e"));
    }

    [Fact]
    public void NegativePassIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeRunIdentity("c", 1, "run", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunEffectIdentity("c", 1, "run", -1, "e"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunRecoverySnapshot("c", "run", -1, RunStatus.Active));
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Stopped)]
    [InlineData(RunStatus.Failed)]
    [InlineData((RunStatus)99)]
    public void RecoveryRejectsNonLiveStatuses(RunStatus status)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunRecoverySnapshot("c", "run", 0, status));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RunEffect.RecoverDurableRun(new RunEffectIdentity("c", 1, "run", 0, "e"), status));
    }

    [Theory]
    [InlineData("other", "run", 0)]
    [InlineData("c", "other", 0)]
    [InlineData("c", "run", 1)]
    public void RecoveryStateRejectsMismatchedEffect(string conversation, string run, int pass)
    {
        var snapshot = new RunRecoverySnapshot("c", "run", 0, RunStatus.Active);
        Assert.Throws<ArgumentException>(() => new RunState.Recovering(snapshot,
            new RunEffectIdentity(conversation, 1, run, pass, "e")));
    }

    [Fact]
    public void TransitionCopiesEffectsAndComparesTheirOrderByValue()
    {
        var identity = new RunEffectIdentity("c", 1, "run", 0, "e");
        RunEffect[] source = [new RunEffect.RecoverDurableRun(identity, RunStatus.Active)];
        var state = new RunState.Idle("c");
        var transition = new Transition(state, source);
        var equal = new Transition(new RunState.Idle("c"),
            [new RunEffect.RecoverDurableRun(new RunEffectIdentity("c", 1, "run", 0, "e"), RunStatus.Active)]);
        source[0] = new RunEffect.RunRecoveryFailed(identity);
        Assert.Equal(equal, transition);
        Assert.Equal(equal.GetHashCode(), transition.GetHashCode());
        Assert.IsType<RunEffect.RecoverDurableRun>(Assert.Single(transition.Effects));
        var mutableView = Assert.IsAssignableFrom<IList<RunEffect>>(transition.Effects);
        Assert.Throws<NotSupportedException>(() => mutableView[0] = source[0]);
        var first = transition.Effects[0];
        var second = source[0];
        Assert.NotEqual(new Transition(state, [first, second]), new Transition(state, [second, first]));
        Assert.NotEqual(transition, new Transition(state, transition.Effects, CommandRejection.IllegalState));
    }

    [Fact]
    public void NullProtocolValuesFailAtConstruction()
    {
        var snapshot = new RunRecoverySnapshot("c", "run", 0, RunStatus.Active);
        var identity = new RunEffectIdentity("c", 1, "run", 0, "e");
        Assert.Throws<ArgumentNullException>(() => new RunState.Recovering(null!, identity));
        Assert.Throws<ArgumentNullException>(() => new RunState.Recovering(snapshot, null!));
        Assert.Throws<ArgumentNullException>(() => new ConversationCommand.Recover(null!));
        Assert.Throws<ArgumentNullException>(() => new ConversationCommand.RecoveryCompleted(null!, true));
        Assert.Throws<ArgumentNullException>(() => new RunEffect.RecoverDurableRun(null!, RunStatus.Active));
        Assert.Throws<ArgumentNullException>(() => new RunEffect.RunRecoveryFailed(null!));
        Assert.Throws<ArgumentNullException>(() => new Transition(null!));
        Assert.Throws<ArgumentException>(() => new Transition(new RunState.Idle("c"), [null!]));
    }
}
