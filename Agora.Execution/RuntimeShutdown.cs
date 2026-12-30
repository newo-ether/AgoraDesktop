namespace Agora.Execution;

// Cancellation callbacks may synchronously reenter DisposeAsync. Publish
// completion first and never run callbacks or a drain under the publication lock.
internal sealed class RuntimeShutdown
{
    private readonly object gate = new();
    private Task? pending;

    internal bool Started() => Volatile.Read(ref pending) != null;

    internal ValueTask Begin(Func<Task<IReadOnlyCollection<Exception>>> drain)
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (pending != null) return new(pending);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref pending, completion.Task);
        }
        _ = FinishAsync(drain, completion);
        return new(completion.Task);
    }

    private static async Task FinishAsync(Func<Task<IReadOnlyCollection<Exception>>> drain, TaskCompletionSource completion)
    {
        try
        {
            var failures = await drain().ConfigureAwait(false);
            if (failures.Count == 0) completion.TrySetResult();
            else completion.TrySetException(failures);
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
}
