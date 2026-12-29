using Agora.Storage;

namespace Agora.Execution;

// The editor can keep accepting keystrokes while SQLite has a writer. A send
// seals the current batch and freezes its exact revision before later edits.
public sealed class ComposerTextWriter
{
    private sealed record Edit(string Owner, string Text, long Epoch, string InitialPair);
    private readonly object gate = new();
    private readonly Dictionary<string, Edit> latest = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Edit> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> failures = new(StringComparer.Ordinal);
    private readonly SqliteConversationStore store;
    private Task tail = Task.CompletedTask;
    private bool scheduled, closed;
    public event Action<string, Exception>? Failed;

    internal ComposerTextWriter(SqliteConversationStore store) => this.store = store;

    public void Queue(string owner, string text, long epoch)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var initialPair = latest.TryGetValue(owner, out var last) && last.Epoch == epoch && last.Text.Length != 0
                ? last.InitialPair : store.NewChatSync.DefaultPair;
            latest[owner] = pending[owner] = new Edit(owner, text, epoch, initialPair);
            if (scheduled) return;
            scheduled = true;
            _ = ScheduleAsync();
        }
    }

    private async Task ScheduleAsync()
    {
        await Task.Delay(80).ConfigureAwait(false);
        lock (gate)
        {
            scheduled = false;
            Seal();
        }
    }

    public string? PendingText(string owner, long epoch)
    {
        lock (gate) return latest.TryGetValue(owner, out var edit) && edit.Epoch == epoch ? edit.Text : null;
    }

    public ComposerDraft WithPendingText(string owner, long epoch, ComposerDraft draft)
    {
        lock (gate)
        {
            if (!latest.TryGetValue(owner, out var edit) || edit.Epoch != epoch) return draft;
            string? choice = draft.ExplicitSyncChoice ? draft.SyncPair
                : edit.Text.Length == 0 && draft.Attachments.Count == 0 ? null
                : draft.SyncPair ?? (draft.Text.Length > 0 || draft.Attachments.Count > 0 ? "" : edit.InitialPair);
            return draft with { Text = edit.Text, SyncPair = choice };
        }
    }

    private void Seal()
    {
        if (pending.Count == 0) return;
        var batch = pending.Values.ToArray();
        pending.Clear();
        var previous = tail;
        tail = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            foreach (var edit in batch)
            {
                Exception? failure = null;
                try { store.TryWriteComposerText(edit.Owner, edit.Text, edit.Epoch, edit.InitialPair); }
                catch (Exception error) { failure = error; }
                lock (gate)
                {
                    if (failure is null)
                    {
                        failures.Remove(edit.Owner);
                        if (ReferenceEquals(latest.GetValueOrDefault(edit.Owner), edit)) latest.Remove(edit.Owner);
                    }
                    else failures[edit.Owner] = failure;
                }
                if (failure != null)
                {
                    try { Failed?.Invoke(edit.Owner, failure); }
                    catch (Exception observer) { System.Diagnostics.Trace.TraceWarning(observer.GetType().Name); }
                }
            }
        });
    }

    private void Retry(string owner)
    {
        if (failures.ContainsKey(owner) && latest.TryGetValue(owner, out var edit))
            pending[owner] = edit;
    }

    public Task<FrozenComposerInput> FreezeAsync(string owner, long epoch)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            Retry(owner);
            Seal();
            var previous = tail;
            var result = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                lock (gate)
                    if (failures.TryGetValue(owner, out var error)) throw new IOException("Draft save failed.", error);
                var draft = store.ReadComposerDraft(owner);
                if (store.CaptureDraftEpoch(owner) != epoch) throw new InvalidOperationException("Conversation deleted.");
                return new FrozenComposerInput(owner, draft.TextRevision, draft.Text, draft.Attachments, draft.SyncPair) { Epoch = epoch };
            });
            // A rejected freeze must not fault the queue for the next editor.
            tail = ObserveFreezeAsync(result);
            return result;
        }
    }

    private static async Task ObserveFreezeAsync(Task freeze) =>
        await freeze.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    public Task FlushAsync()
    {
        lock (gate)
        {
            foreach (var owner in failures.Keys) Retry(owner);
            Seal();
            return tail;
        }
    }

    internal async Task CloseAsync()
    {
        Task flush;
        lock (gate)
        {
            closed = true;
            flush = FlushAsync();
        }
        await flush.ConfigureAwait(false);
        lock (gate)
            if (failures.Count > 0) throw new AggregateException("Could not save drafts.", failures.Values);
    }
}
