namespace Agora.Execution.Sync;

// Start and stop are serialized by PeerSyncService. Stop may be called by
// the listener itself after enrollment expires, so it must never wait inline.
internal sealed class PeerListener
{
    private volatile CancellationTokenSource? worker;
    internal bool Running => worker != null;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal void Start(Func<CancellationToken, Task> listen)
    {
        if (worker != null) throw new InvalidOperationException("Peer listener already started.");
        var previous = Pending;
        worker = new CancellationTokenSource();
        var token = worker.Token;
        Pending = Task.Run(async () =>
        {
            // A rapid resume cannot reuse the socket or staging directory while
            // a previous exchange is still closing its files.
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!token.IsCancellationRequested) await listen(token).ConfigureAwait(false);
        });
    }

    internal void Stop()
    {
        if (worker is not { } active) return;
        worker = null;
        Pending = RetireAsync(active, Pending);
    }

    private static async Task RetireAsync(CancellationTokenSource source, Task worker)
    {
        try { await Task.WhenAll(source.CancelAsync(), worker).ConfigureAwait(false); }
        finally { source.Dispose(); }
    }
}
