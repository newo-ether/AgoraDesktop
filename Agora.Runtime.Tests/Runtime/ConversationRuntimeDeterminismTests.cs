using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConversationRuntimeDeterminismTests
{
    [Fact]
    public void OriginalSendToStopSequenceProducesEqualStatesAndOrderedEffects()
    {
        static Transition[] Replay()
        {
            var input = new RunEffectIdentity("conversation", 1, "run", 0, "input");
            var run = input.RunIdentity();
            var stop = new RunEffectIdentity("conversation", 1, "run", 0, "effect");
            ConversationCommand[] commands = [new ConversationCommand.SendRequested(input),
                new ConversationCommand.InputPersisted(input), new ConversationCommand.StopRequested(run, false, true, "effect"),
                new ConversationCommand.PersistenceSettled(stop, true), new ConversationCommand.CoroutineSettled(run)];
            RunState state = new RunState.Idle("conversation");
            return commands.Select(command =>
            {
                var transition = ConversationRuntimeReducer.Reduce(state, command);
                state = transition.NewState;
                return transition;
            }).ToArray();
        }
        var transitions = Replay();
        Assert.Equal(Replay(), transitions);
        Assert.All(transitions, transition => Assert.True(transition.Accepted));
        Assert.Equal(new RunState.Idle("conversation"), transitions[^1].NewState);
        var identity = new RuntimeRunIdentity("conversation", 1, "run");
        Assert.Equal<RunEffect>([new RunEffect.CancelProviderPass(identity),
            new RunEffect.FinalizeStop(new RunEffectIdentity("conversation", 1, "run", 0, "effect"))], transitions[2].Effects);
        Assert.Empty(transitions[3].Effects);
        Assert.Equal(new RunEffect.ReleaseSlot(identity, SlotReleaseReason.StopBarriersSettled), Assert.Single(transitions[^1].Effects));
    }
}
