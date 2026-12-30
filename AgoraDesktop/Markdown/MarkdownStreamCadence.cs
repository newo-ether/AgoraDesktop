using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// The presenter has one parse loop. Throttle only ordinary stream appends
// and wake its single waiter immediately on corrections or settlement.
internal sealed class MarkdownStreamCadence
{
    private long _lastPassMs;
    private long _lastParseAt;
    private TaskCompletionSource? _wake;

    internal void Wake()
    {
        _lastParseAt = 0;
        _wake?.TrySetResult();
    }

    internal async ValueTask<bool> TryBeginAsync(bool streaming, int length)
    {
        // Adapt to the measured work while keeping the old length-based ceiling.
        int ceiling = length >= 48000 ? 300 : length >= 24000 ? 200 : length >= 8192 ? 120 : 0;
        if (streaming && ceiling > 0 && _lastParseAt != 0)
        {
            long interval = Math.Clamp(4 * _lastPassMs, 80, ceiling);
            long wait = interval - (Environment.TickCount64 - _lastParseAt);
            if (wait > 0)
            {
                _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.WhenAny(Task.Delay((int)wait), _wake.Task);
                _wake = null;
                return false;
            }
        }
        _lastParseAt = Environment.TickCount64;
        return true;
    }

    internal void Finish()
    {
        if (_lastParseAt != 0) _lastPassMs = Environment.TickCount64 - _lastParseAt;
    }
}
