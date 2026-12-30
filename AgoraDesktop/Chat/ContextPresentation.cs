using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

// Selection, sampling and publication are serialized by the UI context.
internal sealed class ContextPresentation(
    Func<string, OpenAiChatConfiguration, CancellationToken, DurableGraphSnapshot?, Task<ContextUsage>> estimate,
    Func<DesktopContextOptions> options,
    Func<string, OpenAiChatConfiguration, CancellationToken, Task<IReadOnlySet<string>>> retainedIds,
    Action<bool> repaint) : IDisposable
{
    private const int StreamingIntervalMs = 500;
    private string? conversation;
    private long? lastSample;
    private CancellationTokenSource? pending;
    private IReadOnlySet<string>? retained;
    private bool disposed;

    public ContextUsage? Usage { get; private set; }
    public IReadOnlySet<string>? Retained => retained != null && options().Visualize ? retained : null;

    // Every committed visit retires the previous one, even for the same ID.
    public void Select(string id)
    {
        if (disposed) return;
        CancelPending();
        conversation = id;
        lastSample = null;
        Publish(null, null, animate: false);
    }

    public async Task RefreshAsync(OpenAiChatConfiguration? configuration, DurableGraphSnapshot? graph, long now)
    {
        if (disposed || conversation is not { } id) return;
        if (graph?.Conversation.Id != id) graph = null;
        if (configuration != null && lastSample is { } previous && now - previous < StreamingIntervalMs &&
            graph?.Runs.Any(run => run.IsLive) == true) return;

        CancelPending();
        if (configuration == null)
        {
            lastSample = null;
            Publish(null, null, animate: true);
            return;
        }

        lastSample = now;
        using var request = pending = new CancellationTokenSource();
        var token = request.Token;
        ContextUsage? usage;
        IReadOnlySet<string>? ids;
        try
        {
            (usage, ids) = await Task.Run(async () =>
            {
                // The display graph includes streaming text ahead of durable checkpoints.
                var value = await estimate(id, configuration, token, graph);
                token.ThrowIfCancellationRequested();
                var kept = options().Visualize ? await retainedIds(id, configuration, token) : null;
                return (value, kept);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            usage = null;
            ids = null;
        }
        if (pending != request) return;
        pending = null;
        Publish(usage, ids, animate: true);
    }

    private void Publish(ContextUsage? usage, IReadOnlySet<string>? ids, bool animate)
    {
        Usage = usage;
        retained = ids;
        repaint(animate);
    }

    private void CancelPending()
    {
        var previous = pending;
        pending = null;
        previous?.Cancel();
    }

    public void Dispose()
    {
        disposed = true;
        CancelPending();
    }
}
