using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Threading;

namespace AgoraDesktop;

// One visible subscription. The mailbox owns the queue, and a detached
// subscription cannot publish an already posted callback into a new page.
internal sealed class ComposerQueueWatch : IDisposable
{
    private readonly ConversationRuntime owner;
    private readonly Action<ComposerQueueWatch, QueuedMessage[]> present;
    private readonly Action paused;
    private QueuedMessage[] items = [];
    private Exception? previousError;
    private long revision;
    private bool disposed;

    public ComposerQueueWatch(ConversationRuntime owner, Action<ComposerQueueWatch, QueuedMessage[]> present, Action paused)
    {
        this.owner = owner;
        this.present = present;
        this.paused = paused;
        owner.QueueChanged += Changed;
        Changed();
    }

    public string ConversationId => owner.ConversationId;
    public bool HasItems => items.Length != 0;

    private void Changed() => Dispatcher.UIThread.Post(async () =>
    {
        if (disposed) return;
        long request = ++revision;
        try
        {
            var next = await owner.ReadQueueAsync();
            if (disposed || revision != request) return;
            var error = owner.PendingGuidanceError;
            if (error != null && !ReferenceEquals(error, previousError)) paused();
            previousError = error;
            if (items.SequenceEqual(next)) return;
            items = next;
            present(this, next);
        }
        catch (ObjectDisposedException) { /* Conversation removal won the race. */ }
    });

    public async Task RemoveAsync(string id)
    {
        if (disposed || !items.Any(item => item.Id == id)) return;
        try { await owner.RemoveQueuedAsync(id); }
        catch (ObjectDisposedException) { /* Conversation removal won the race. */ }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        owner.QueueChanged -= Changed;
        items = [];
        previousError = null;
    }
}
