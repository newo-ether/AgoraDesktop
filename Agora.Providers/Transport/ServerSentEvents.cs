using System.Runtime.CompilerServices;
using System.Text;

namespace Agora.Providers;

public sealed record ServerSentEvent(string Event, string Data, string Id);

public static class ServerSentEvents
{
    public static async IAsyncEnumerable<ServerSentEvent> ReadAsync(Stream stream,
        int maxEventCharacters = 1_048_576, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEventCharacters);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 2048, leaveOpen: true);
        var buffer = new char[2048];
        var line = new StringBuilder();
        var data = new StringBuilder();
        var eventType = "";
        var lastId = "";
        var firstCharacter = true;
        var afterCr = false;
        var eventCharacters = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) yield break; // An unterminated final event is discarded, not dispatched.
            for (var i = 0; i < read; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ch = buffer[i];
                if (firstCharacter)
                {
                    firstCharacter = false;
                    if (ch == '\uFEFF') continue;
                }
                if (afterCr && ch == '\n') { afterCr = false; continue; }
                afterCr = ch == '\r';
                if (ch is not ('\r' or '\n'))
                {
                    if (++eventCharacters > maxEventCharacters)
                        throw new InvalidDataException("SSE event exceeds the character limit.");
                    line.Append(ch);
                    continue;
                }
                if (line.Length == 0)
                {
                    eventCharacters = 0;
                    if (data.Length > 0)
                    {
                        yield return new(eventType.Length == 0 ? "message" : eventType,
                            data.ToString(0, data.Length - 1), lastId);
                        data.Clear();
                    }
                    eventType = "";
                    continue;
                }
                var current = line.ToString();
                line.Clear();
                if (current[0] == ':') continue;
                var colon = current.IndexOf(':');
                var field = colon < 0 ? current : current[..colon];
                var value = colon < 0 ? "" : current[(colon + 1)..];
                if (value.StartsWith(' ')) value = value[1..];
                switch (field)
                {
                    case "data": data.Append(value).Append('\n'); break;
                    case "event": eventType = value; break;
                    case "id" when !value.Contains('\0'): lastId = value; break;
                    // retry belongs to EventSource reconnection, which this single-request reader does not perform.
                }
            }
        }
    }
}
