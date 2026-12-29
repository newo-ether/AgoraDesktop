namespace Agora.Execution;

// One permit per child, across provider passes, FIFO drains and automatic compact.
// Delegation fails fast at capacity. A manually opened child's worker can wait.
internal sealed class AgentCapacity(Func<int> limit)
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> active = new(StringComparer.Ordinal);
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<string>? Changed;
    public string[] Snapshot()
    {
        lock (gate) return active.Keys.ToArray();
    }

    public bool Reserve(string parent, string id) => Acquire(parent, id, true, default, out _);

    public async Task EnterAsync(string parent, string id, CancellationToken token)
    {
        while (true)
        {
            Acquire(parent, id, false, token, out var signal);
            if (signal == null) return;
            await signal.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private bool Acquire(string parent, string id, bool failFast, CancellationToken token, out Task? signal)
    {
        signal = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            TaskCompletionSource observed;
            lock (gate)
            {
                if (active.ContainsKey(id)) return false;
                observed = changed;
            }
            // Reading the limit can take the settings lock and perform I/O.
            // A published edit pulses after releasing that lock. Recheck
            // the signal to avoid using an obsolete limit or missing a wakeup.
            int max = limit();
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (active.ContainsKey(id)) return false;
                if (observed != changed) continue;
                int count = active.Values.Count(p => p == parent);
                if (count >= max)
                {
                    if (failFast)
                        throw new InvalidOperationException($"Running {count}/{max} subagents. Use agent_wait before starting another.");
                    signal = observed.Task;
                    return false;
                }
                active[id] = parent;
            }
            Changed?.Invoke(id);
            return true;
        }
    }

    public void Release(string id)
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            if (!active.Remove(id)) return;
            previous = RotateSignal();
        }
        previous.TrySetResult();
        Changed?.Invoke(id);
    }

    public void Pulse()
    {
        TaskCompletionSource previous;
        lock (gate) previous = RotateSignal();
        previous.TrySetResult();
    }

    private TaskCompletionSource RotateSignal()
    {
        var previous = changed;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return previous;
    }
}
