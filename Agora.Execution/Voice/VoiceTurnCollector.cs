namespace Agora.Execution;

/// <summary>One UI-owned utterance. A continuation arriving during transcription joins this turn.</summary>
public sealed class VoiceTurnCollector(
    Func<byte[], CancellationToken, Task<string>> recognize,
    Action<string, bool, CancellationToken> submit,
    Action failed,
    CancellationToken lifetime) : IDisposable
{
    private sealed class Batch(CancellationToken lifetime)
    {
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public readonly Queue<byte[]> Clips = new();
        public readonly List<string> Words = [];
        public bool Capturing, Interrupted, Failed;
        public volatile bool Working;
    }

    // Capture and playback workers may read Processing. Only the UI owner
    // changes batches or consumes the collected transcript.
    private volatile Batch? current = new(lifetime);
    public bool Processing => current is { Working: true } && !lifetime.IsCancellationRequested;
    public bool Active => current is { } batch && !lifetime.IsCancellationRequested &&
        (batch.Capturing || batch.Working || batch.Words.Count != 0);

    public void Begin(bool interrupted)
    {
        if (current is not { } batch || lifetime.IsCancellationRequested) return;
        batch.Capturing = true;
        batch.Interrupted |= interrupted;
    }

    public Task EndAsync(byte[]? clip)
    {
        if (current is not { Capturing: true } batch || lifetime.IsCancellationRequested) return Task.CompletedTask;
        batch.Capturing = false;
        if (clip != null)
        {
            if (batch.Clips.Count >= 8 || batch.Clips.Sum(x => x.Length) + clip.Length > 10_000_000)
            {
                batch.Clips.Clear();
                batch.Failed = true;
            }
            else batch.Clips.Enqueue(clip);
        }
        return batch.Working ? Task.CompletedTask : DrainAsync(batch);
    }

    private async Task DrainAsync(Batch batch)
    {
        batch.Working = true;
        var token = batch.Stop.Token;
        try
        {
            while (!batch.Failed && batch.Clips.TryDequeue(out var clip))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(1));
                try
                {
                    var text = await recognize(clip, timeout.Token).WaitAsync(timeout.Token);
                    if (token.IsCancellationRequested || batch != current) return;
                    if (VoiceTurnDetector.IsSpeech(text)) batch.Words.Add(text.Trim());
                }
                catch (Exception) when (token.IsCancellationRequested) { return; }
                catch (Exception) { batch.Failed = true; }
            }
            if (batch.Capturing || batch != current || token.IsCancellationRequested) return;
            string transcript = string.Join("\n", batch.Words);
            bool interrupted = batch.Interrupted;
            bool error = batch.Failed;
            batch.Clips.Clear();
            batch.Words.Clear();
            batch.Interrupted = batch.Failed = false;
            if (error) failed();
            else if (transcript.Length > 0) submit(transcript, interrupted, token);
        }
        finally { batch.Working = false; }
    }

    // Revoke ownership before cancellation. A recognizer can finish synchronously from Cancel().
    public void Reset()
    {
        if (current is not { } old || lifetime.IsCancellationRequested) return;
        current = new(lifetime);
        Retire(old);
    }

    public void Dispose()
    {
        if (current is not { } old) return;
        current = null;
        Retire(old);
    }

    private static void Retire(Batch batch)
    {
        batch.Clips.Clear();
        batch.Words.Clear();
        try { batch.Stop.Cancel(); }
        finally { batch.Stop.Dispose(); }
    }
}
