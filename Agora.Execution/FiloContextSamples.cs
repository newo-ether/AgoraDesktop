using System.Runtime.CompilerServices;
using Agora.Storage;

namespace Agora.Execution;

// Keep only revision markers. Neither a chat graph nor a configuration or its
// credential-bearing settings document is retained by an idle sample.
internal sealed record FiloContextScope(bool Live, string? Turn, int Pass, string? Tail,
    string Model, string ApiModel, int Protocol, object Settings, int Selection, long Changed)
{
    private static readonly ConditionalWeakTable<JsonObjectPayload, object> revisions = new();

    internal static FiloContextScope Capture(ChatPath path, OpenAiChatConfiguration config, bool live, JsonObjectPayload settings)
    {
        var graph = path.Graph;
        var chat = graph.Conversation;
        var run = live ? graph.Runs.LastOrDefault(r => r.IsLive) : graph.Runs.LastOrDefault();
        var selected = new HashCode();
        selected.Add(chat.ModelId);
        selected.Add(chat.Payload.Json);
        selected.Add(run?.Status);
        foreach (var row in path.Selected)
        {
            selected.Add(row.Id);
            if (!row.Id.StartsWith("compact_", StringComparison.Ordinal)) continue;
            selected.Add(row.Status);
            if (row.Status == StoredMessageStatus.Success) selected.Add(row.Payload.Json);
        }
        return new(live, run?.Id, run?.CurrentPass ?? 0, path.Selected.LastOrDefault()?.Id,
            config.Model, config.ApiModel, (int)config.Protocol, revisions.GetOrCreateValue(settings),
            selected.ToHashCode(), live ? 0 : chat.DataChangedAt);
    }
}

internal sealed class FiloContextSamples(Func<long>? clock = null)
{
    private const int LiveIntervalMs = 500;
    private const int IdleIntervalMs = 30_000;
    private const int MaxEntries = 32;
    private sealed class Entry(long first)
    {
        public readonly long First = first;
        public long Requested, Applied, Captured;
        public bool Sampled;
        public FiloContextScope? Scope;
        public ContextUsage? Value;
        public TaskCompletionSource<ContextUsage?>? Pending;
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim capacity = new(2);
    private long sequence;
    private long Now => clock?.Invoke() ?? Environment.TickCount64;

    internal long Begin(string id)
    {
        lock (entries)
        {
            long order = ++sequence;
            if (!entries.TryGetValue(id, out var entry))
            {
                if (entries.Count >= MaxEntries) entries.Remove(entries.MinBy(pair => pair.Value.Requested).Key);
                entries[id] = entry = new(order);
            }
            return entry.Requested = order;
        }
    }

    internal void Remove(string id)
    {
        lock (entries) entries.Remove(id);
    }

    internal async Task<ContextUsage?> ReadAsync(string id, long order, FiloContextScope? scope,
        Func<Task<ContextUsage>> estimate, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            TaskCompletionSource<ContextUsage?> pending;
            bool owner;
            lock (entries)
            {
                if (!entries.TryGetValue(id, out var entry) || order < entry.First) return null;
                // A delayed page can finish resolving its model after a newer
                // page. Even in the same turn it must not re-price its older text.
                if (order < entry.Applied)
                {
                    if (entry.Scope != scope) return null;
                    if (entry.Pending == null && entry.Sampled) return entry.Value;
                    // Join the newer request. If its owner cancelled before any
                    // sample existed, a surviving reader can take over.
                }
                else entry.Applied = order;
                if (entry.Scope != scope)
                {
                    entry.Scope = scope;
                    entry.Sampled = false;
                    entry.Value = null;
                    entry.Pending = null;
                }
                if (scope == null) return null;
                if (entry.Sampled && Now - entry.Captured < (scope.Live || entry.Value == null ? LiveIntervalMs : IdleIntervalMs))
                    return entry.Value;
                owner = entry.Pending == null;
                pending = entry.Pending ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            if (!owner)
            {
                try { return await pending.Task.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
            }
            ContextUsage? sample = null;
            bool cancelled = false;
            long started = 0;
            try
            {
                await capacity.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    lock (entries)
                        if (entries.GetValueOrDefault(id)?.Pending != pending) return null;
                    started = Now;
                    var measured = await estimate().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    sample = measured with { ImageEstimates = [] };
                    return sample;
                }
                finally { capacity.Release(); }
            }
            catch (OperationCanceledException) { cancelled = true; throw; }
            catch (Exception) when (token.IsCancellationRequested)
            {
                cancelled = true;
                throw new OperationCanceledException(token);
            }
            catch (Exception)
            {
                // Missing historical media can prevent pricing independently of page access.
                return null;
            }
            finally
            {
                lock (entries)
                {
                    if (entries.TryGetValue(id, out var entry) && entry.Pending == pending)
                    {
                        entry.Pending = null;
                        if (!cancelled)
                        {
                            entry.Sampled = true;
                            entry.Value = sample;
                            entry.Captured = started;
                        }
                    }
                }
                if (cancelled) pending.TrySetCanceled();
                else pending.TrySetResult(sample);
            }
        }
    }
}
