using Agora.Runtime;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    private volatile bool graphMaintenance;

    internal Task ReserveGraphMaintenanceAsync() => InvokeAsync(() =>
    {
        if (state is not RunState.Idle || ownedRun is not null || guidance.Count != 0 || preparingGuidance || afterRun is not null || afterCompact is not null)
            throw new InvalidOperationException("Import requires every conversation to be idle without pending guidance.");
        graphMaintenance = true;
        return true;
    }, internalWork: true);

    internal Task ReleaseGraphMaintenanceAsync() => InvokeAsync(() => { graphMaintenance = false; return true; }, internalWork: true);
}
