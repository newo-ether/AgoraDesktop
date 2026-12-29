namespace Agora.Execution;

// A cancelled sign-in still owns the provider until it has finished unwinding.
// Other providers do not wait for it, and no account code runs under the registry lock.
internal sealed class AccountActions
{
    private sealed class Pending
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Cancellation;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Pending> active = new(StringComparer.Ordinal);
    private bool closed;

    internal Task Start(string provider, Func<CancellationToken, Task> action)
    {
        Pending next;
        Pending? previous;
        lock (gate)
        {
            if (closed) return Task.CompletedTask;
            if (active.TryGetValue(provider, out previous)) RequestStop(previous);
            next = new();
            active[provider] = next;
        }
        _ = RunAsync(provider, next, previous?.Done.Task, action);
        return next.Done.Task;
    }

    internal void Cancel(string provider)
    {
        lock (gate)
        {
            if (active.TryGetValue(provider, out var pending)) RequestStop(pending);
        }
    }

    internal Task CloseAsync()
    {
        lock (gate)
        {
            closed = true;
            foreach (var entry in active.Values) RequestStop(entry);
            return Task.WhenAll(active.Values.Select(entry => entry.Done.Task));
        }
    }

    // CancelAsync marks the token immediately but dispatches user callbacks outside the lock.
    private static void RequestStop(Pending entry) => entry.Cancellation ??= entry.Stop.CancelAsync();

    private async Task RunAsync(string provider, Pending current, Task? predecessor, Func<CancellationToken, Task> action)
    {
        try
        {
            if (predecessor is not null) await predecessor.ConfigureAwait(false);
            current.Stop.Token.ThrowIfCancellationRequested();
            await action(current.Stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (current.Stop.IsCancellationRequested) { }
        catch (Exception error) { Report("action", error); }
        finally
        {
            Task? cancellation;
            lock (gate)
            {
                cancellation = current.Cancellation;
                if (cancellation is null) Complete(provider, current);
            }
            if (cancellation is not null)
            {
                try { await cancellation.ConfigureAwait(false); }
                catch (Exception error) { Report("cancellation", error); }
                lock (gate) Complete(provider, current);
            }
        }
    }

    private void Complete(string provider, Pending current)
    {
        if (active.GetValueOrDefault(provider) == current) active.Remove(provider);
        current.Stop.Dispose();
        current.Done.TrySetResult();
    }

    internal static void Report(string operation, Exception failure) =>
        System.Diagnostics.Trace.TraceWarning("Account {0} failed ({1})", operation, failure.GetType().Name);
}
