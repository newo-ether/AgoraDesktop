using Agora.Runtime;

namespace Agora.Execution;

internal sealed class RunOwnership(string conversationId)
{
    private RunState state = new RunState.Idle(conversationId);
    private long ownerToken;

    internal string ConversationId => conversationId;
    internal RunState State => state;
    internal AcceptedRun? Current { get; private set; }

    // The mailbox swaps one immutable RunState reference at a time, so a volatile read is
    // safe outside it. Display reads this to decide which conversations belong to a live run.
    internal bool HasActiveRun => Volatile.Read(ref state) is not RunState.Idle;

    internal void Claim(AcceptedRun work) => Current = work;

    internal void Release(AcceptedRun work)
    {
        if (ReferenceEquals(Current, work)) Current = null;
    }

    internal Transition Apply(ConversationCommand command)
    {
        var transition = ConversationRuntimeReducer.Reduce(state, command);
        state = transition.NewState;
        return transition;
    }

    internal long NextOwnerToken() => ownerToken = checked(ownerToken + 1);
}
