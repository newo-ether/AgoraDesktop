using Agora.Runtime;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    private volatile bool graphMaintenance;

    internal Task ReserveGraphMaintenanceAsync() => InvokeAsync(() =>
    {
        if (graphMaintenance || state is not RunState.Idle || ownedRun is not null || guidance.Count != 0 || preparingGuidance || afterRun is not null || afterCompact is not null)
            throw new InvalidOperationException("Import requires every conversation to be idle without pending guidance.");
        graphMaintenance = true;
        return true;
    }, internalWork: true);

    // Called only after the root is reserved. Block new submissions and let the
    // ordinary cancellation and persistence path finish before removing any row.
    internal Task<Task?> ReserveChildDeletionAsync(string parent) => InvokeAsync(() =>
    {
        if (Agora.Storage.SqliteConversationStore.AgentParent(store.ReadChatHeader(ConversationId)) != parent)
            throw new InvalidOperationException("The child no longer belongs to this conversation.");
        afterRun = null;
        afterCompact = null;
        var work = ownedRun;
        if (work != null) RequestOwnedStop(work);
        graphMaintenance = true;
        return (Task?)work?.Completion.Task;
    });

    internal Task EndChildDeletionAsync(bool deleted) => InvokeOwnedAsync(() =>
    {
        graphMaintenance = deleted;
        if (deleted)
        {
            guidance.Clear();
            PendingGuidanceError = null;
            OnSettled = null;
            AgentSlots?.Release(ConversationId);
            NotifyQueue();
        }
        else DrainGuidance();
        return true;
    });

    // Called from the mailbox after a branch or agent deletion commits.
    internal void SealDeletedGraph() => graphMaintenance = true;

    internal Task ReleaseGraphMaintenanceAsync() => InvokeAsync(() => { graphMaintenance = false; return true; }, internalWork: true);
}
