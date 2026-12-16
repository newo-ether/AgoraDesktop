using Agora.Runtime;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    internal ExecutionRun? StartGraphGeneration(PreparedGuidance prepared, CancellationToken token) =>
        StartSend(prepared.Request, prepared.Worker, token);

    public Task<T> MutateIdleGraphAsync<T>(Func<T> mutation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        return InvokeAsync(() =>
        {
            if (state is not RunState.Idle || ownedRun is not null || guidance.Count != 0)
                throw new InvalidOperationException("Graph edits require an idle conversation without pending guidance.");
            return mutation();
        }, token);
    }
}
