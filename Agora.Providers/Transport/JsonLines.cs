using System.Runtime.CompilerServices;
using System.Text;

namespace Agora.Providers;

internal static class JsonLines
{
    public static async IAsyncEnumerable<ServerSentEvent> ReadAsync(Stream stream,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 2048, leaveOpen: true);
        var buffer = new char[2048];
        var line = new StringBuilder();
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0)
            {
                if (line.Length > 0) yield return new("message", line.ToString().TrimEnd('\r'), "");
                yield break;
            }
            foreach (var ch in buffer.Take(count))
            {
                token.ThrowIfCancellationRequested();
                if (ch == '\n')
                {
                    if (line.Length > 0) yield return new("message", line.ToString().TrimEnd('\r'), "");
                    line.Clear();
                }
                else
                {
                    if (line.Length == 1_048_576) throw new InvalidDataException("JSON line exceeds the character limit.");
                    line.Append(ch);
                }
            }
        }
    }
}
