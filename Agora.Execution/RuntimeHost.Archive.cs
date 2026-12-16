namespace Agora.Execution;

public sealed partial class RuntimeHost
{
    private bool graphMaintenance;
    private TaskCompletionSource? archiveFinished;

    internal async Task<T> MutateArchiveAsync<T>(Func<T> mutation, CancellationToken token)
    {
        ConversationRuntime[] current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (graphMaintenance) throw new InvalidOperationException("Another conversation import is in progress.");
            graphMaintenance = true;
            archiveFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = sessions.Values.ToArray();
        }
        var reserved = new List<ConversationRuntime>();
        try
        {
            foreach (var session in current)
            {
                token.ThrowIfCancellationRequested();
                await session.ReserveGraphMaintenanceAsync().ConfigureAwait(false);
                reserved.Add(session);
            }
            token.ThrowIfCancellationRequested();
            return mutation();
        }
        finally
        {
            try
            {
                foreach (var session in reserved) await session.ReleaseGraphMaintenanceAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (gate) { graphMaintenance = false; archiveFinished!.TrySetResult(); archiveFinished = null; }
            }
        }
    }
}
