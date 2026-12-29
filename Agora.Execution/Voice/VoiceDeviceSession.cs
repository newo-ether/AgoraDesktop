namespace Agora.Execution;

// A single window owns one microphone or one read-aloud operation. Cancellation
// revokes callbacks immediately, while the device remains busy until released.
// All decisions run on the owner context. A driver only observes its token.
public sealed class VoiceDeviceSession
{
    public enum Mode { Reading, Dictation, Call }

    public sealed class Lease : IDisposable
    {
        private readonly VoiceDeviceSession session;
        private readonly CancellationTokenSource source = new();
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool disposed;

        internal Lease(VoiceDeviceSession session, Mode mode, Task previous)
        {
            this.session = session;
            Kind = mode;
            Token = source.Token;
            Ready = previous;
        }

        public Mode Kind { get; }
        public CancellationToken Token { get; }
        public Task Ready { get; }
        public bool Current => session.active == this && !Token.IsCancellationRequested;
        internal Task Released => released.Task;
        internal void Cancel() => source.Cancel();

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (session.active == this) session.active = null;
            source.Dispose();
            released.SetResult();
        }
    }

    private Lease? active;
    private Task release = Task.CompletedTask;
    private bool closed;
    public Mode? Current => active?.Kind;

    public Lease? TryBegin(Mode mode)
    {
        if (closed || active is { Kind: not Mode.Reading }) return null;
        var previous = active;
        var next = active = new Lease(this, mode, release);
        release = release.IsCompleted ? next.Released : Task.WhenAll(release, next.Released);
        // Revoke ownership before cancellation can synchronously reenter.
        try { previous?.Cancel(); }
        catch { next.Dispose(); throw; }
        return next;
    }

    public void Stop() => active?.Cancel();

    public Task CloseAsync()
    {
        if (!closed)
        {
            closed = true;
            Stop();
        }
        return release;
    }
}
