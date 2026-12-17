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

    public bool Reserve(string parent, string id)
    {
        int max = limit();
        lock (gate)
        {
            if (active.ContainsKey(id)) return false;
            int count = active.Values.Count(p => p == parent);
            if (count >= max)
                throw new InvalidOperationException($"Running {count}/{max} subagents. Use agent_wait before starting another.");
            active[id] = parent;
        }
        Changed?.Invoke(id);
        return true;
    }

    public async Task EnterAsync(string parent, string id, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task signal;
            lock (gate)
            {
                if (active.ContainsKey(id)) return;
                if (active.Values.Count(p => p == parent) < limit())
                {
                    active[id] = parent;
                    break;
                }
                signal = changed.Task;
            }
            await signal.WaitAsync(token).ConfigureAwait(false);
        }
        Changed?.Invoke(id);
    }

    public void Release(string id)
    {
        lock (gate)
        {
            if (!active.Remove(id)) return;
            Pulse();
        }
        Changed?.Invoke(id);
    }

    public void Pulse()
    {
        lock (gate)
        {
            var previous = changed;
            changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }
}
