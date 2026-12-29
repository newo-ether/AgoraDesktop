using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

// An async chooser or frame may finish after screen sharing was stopped
// or replaced. Revoke the old capture before cancelling native callbacks.
internal sealed class VoiceVisionSession
{
    private sealed class Capture(IVoiceVision source, CancellationToken lifetime)
    {
        public readonly IVoiceVision Source = source;
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public Action Ended = null!;
        public bool Ready;
    }

    private Capture? current;
    public bool Active => current != null;
    public bool Ready => current is { Ready: true } capture && !capture.Stop.IsCancellationRequested;

    public async Task<bool> StartAsync(IVoiceVision source, Window owner, bool screen,
        CancellationToken lifetime, Action ended)
    {
        Stop();
        var capture = current = new Capture(source, lifetime);
        capture.Ended = () => Dispatcher.UIThread.Post(() =>
        {
            if (current == capture && !lifetime.IsCancellationRequested) ended();
        });
        source.Ended += capture.Ended;
        try
        {
            if (lifetime.IsCancellationRequested) return false;
            await source.StartAsync(owner, screen, capture.Stop.Token);
            if (current != capture || lifetime.IsCancellationRequested) return false;
            capture.Ready = true;
            return true;
        }
        catch (Exception) when (current != capture || lifetime.IsCancellationRequested) { return false; }
        finally { if (current == capture && !capture.Ready) Stop(); }
    }

    public async Task<byte[]?> SnapshotAsync(CancellationToken token)
    {
        if (current is not { Ready: true } capture) return null;
        using var frame = CancellationTokenSource.CreateLinkedTokenSource(token, capture.Stop.Token);
        try
        {
            var jpeg = await capture.Source.SnapshotAsync(frame.Token);
            token.ThrowIfCancellationRequested();
            return current == capture && !frame.IsCancellationRequested ? jpeg : null;
        }
        catch (Exception) when (current != capture && !token.IsCancellationRequested) { return null; }
    }

    public bool Stop()
    {
        if (current is not { } capture) return false;
        current = null;
        capture.Source.Ended -= capture.Ended;
        try { capture.Stop.Cancel(); }
        finally
        {
            capture.Stop.Dispose();
            capture.Source.Dispose();
        }
        return true;
    }
}
