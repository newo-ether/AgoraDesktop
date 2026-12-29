using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace AgoraDesktop;

// Keep the old connect-only address separate: EOF on a modern connection can
// mean that shutdown interrupted the reply, and must never count as success.
internal sealed class LinuxActivationPipe : IDisposable
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource stopping = new();
    private readonly NamedPipeServerStream server;
    internal Task Completion { get; }

    internal LinuxActivationPipe(string name, bool legacy, Func<CancellationToken, Task<ActivationResult>> activate)
    {
        server = new NamedPipeServerStream(name, legacy ? PipeDirection.In : PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, Options);
        Completion = ListenAsync(activate, stopping.Token);
    }

    private async Task ListenAsync(Func<CancellationToken, Task<ActivationResult>> activate, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                try
                {
                    var reply = await activate(token).ConfigureAwait(false);
                    if (server.CanWrite && !token.IsCancellationRequested)
                        await server.WriteAsync(new[] { (byte)reply }, token).ConfigureAwait(false);
                }
                catch (IOException) when (!token.IsCancellationRequested)
                {
                    // A launcher can go away before its receipt. Keep serving the next one.
                }
                finally
                {
                    if (!token.IsCancellationRequested) server.Disconnect();
                }
            }
        }
        catch (Exception e) when (token.IsCancellationRequested &&
            e is OperationCanceledException or IOException or InvalidOperationException)
        {
            return;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Desktop activation unavailable: " + error.GetType().Name);
        }
    }

    // The startup thread owns a thread-affine mutex, before any UI dispatcher exists.
    internal static ActivationResult Request(string name, bool legacy)
    {
        bool connected = false;
        try
        {
            using var signal = new NamedPipeClientStream(".", name,
                legacy ? PipeDirection.Out : PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            signal.Connect(250);
            connected = true;
            if (legacy) return ActivationResult.Restored;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var interrupt = timeout.Token.Register(signal.Dispose);
            return signal.ReadByte() switch
            {
                (int)ActivationResult.Restored => ActivationResult.Restored,
                (int)ActivationResult.Exiting => ActivationResult.Exiting,
                -1 => ActivationResult.Interrupted,
                _ => ActivationResult.Failed,
            };
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException)
        {
            return connected ? ActivationResult.Interrupted : ActivationResult.Absent;
        }
        catch (UnauthorizedAccessException) { return ActivationResult.Failed; }
    }

    public void Dispose()
    {
        if (stopping.IsCancellationRequested) return;
        try { stopping.Cancel(); }
        finally
        {
            server.Dispose();
            _ = Completion.ContinueWith(_ => stopping.Dispose(), TaskScheduler.Default);
        }
    }
}
