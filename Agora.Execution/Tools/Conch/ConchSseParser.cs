using System.Text;
using System.Text.Json;

namespace Agora.Execution;

public sealed record ConchExecutionResult(string Output, int? ExitCode, string? ErrorMessage, bool TimedOut, string? WarningMessage);

// Conch deliberately uses one event line and one encrypted data line, not generic multiline SSE.
internal static class ConchSseParser
{
    private const int LineLimit = 10 * 1024 * 1024;
    private const int OutputLimit = 1024 * 1024;
    private const int WarningLimit = 8192;

    internal static async Task<ConchExecutionResult> ParseAsync(Stream stream, Func<string, string> decrypt,
        Func<string, Task>? onOutput, CancellationToken token)
    {
        var output = new StringBuilder();
        int outputBytes = 0;
        int? exitCode = null;
        string? error = null, warning = null, pending = null;
        bool timedOut = false, terminal = false, truncated = false;
        long expectedSequence = 0;
        var reader = new WireLines(stream);
        while (await reader.ReadAsync(token).ConfigureAwait(false) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0)
            {
                if (pending is not null) throw Invalid("Event has no data frame.");
                continue;
            }
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                if (terminal || pending is not null) throw Invalid("Unexpected event frame.");
                pending = line[7..].Trim();
                if (pending is not ("line" or "warning" or "result" or "error")) throw Invalid("Unsupported event.");
                continue;
            }
            if (!line.StartsWith("data: ", StringComparison.Ordinal) || pending is null || terminal)
                throw Invalid("Unexpected data or framing.");
            string kind = pending;
            pending = null;
            using var document = JsonDocument.Parse(decrypt(line[6..].Trim()));
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object ||
                RequiredText(data, "_conch_event") != kind ||
                !data.TryGetProperty("_conch_sequence", out var sequence) || sequence.ValueKind != JsonValueKind.Number ||
                !sequence.TryGetInt64(out long actual) || actual != expectedSequence || expectedSequence == long.MaxValue)
                throw Invalid("Event authentication or sequence mismatch.");
            expectedSequence++;
            switch (kind)
            {
                case "line":
                    string text = RequiredText(data, "line", allowBlank: true);
                    if (RequiredText(data, "stream") is not ("stdout" or "stderr")) throw Invalid("Unsupported output stream.");
                    var raw = text + "\n";
                    var delta = new StringBuilder();
                    foreach (var rune in raw.EnumerateRunes())
                    {
                        if (rune.Utf8SequenceLength > OutputLimit - outputBytes) break;
                        delta.Append(rune.ToString());
                        outputBytes += rune.Utf8SequenceLength;
                    }
                    if (delta.Length > 0)
                    {
                        string emitted = delta.ToString(); output.Append(emitted);
                        if (onOutput is not null) await onOutput(emitted).ConfigureAwait(false);
                    }
                    if (delta.Length < raw.Length && !truncated)
                    {
                        truncated = true;
                        warning = Bounded("Conch output was truncated at 1048576 UTF-8 bytes." + (warning is null ? "" : "\n" + warning));
                    }
                    break;
                case "warning":
                    string message = RequiredText(data, "message");
                    warning = Bounded(warning is null ? message : warning + "\n" + message);
                    break;
                case "result":
                    if (!data.TryGetProperty("exit_code", out var code) || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int value))
                        throw Invalid("Result requires an integer exit_code.");
                    exitCode = value; terminal = true;
                    break;
                case "error":
                    error = RequiredText(data, "message");
                    if (data.TryGetProperty("timed_out", out var timeout))
                    {
                        if (timeout.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("timed_out must be boolean.");
                        timedOut = timeout.GetBoolean();
                    }
                    terminal = true;
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (pending is not null || !terminal) throw Invalid("Stream ended without a complete terminal frame; execution outcome is unknown.");
        if (output.Length > 0 && output[^1] == '\n') output.Length--;
        return new(output.ToString(), exitCode, error, timedOut, warning);
    }

    private static string Bounded(string value) => value.Length <= WarningLimit ? value : value[..WarningLimit];
    private static InvalidDataException Invalid(string reason) => new("Invalid Conch SSE stream: " + reason);
    private static string RequiredText(JsonElement row, string name, bool allowBlank = false)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            !allowBlank && string.IsNullOrWhiteSpace(value.GetString())) throw Invalid("Missing or invalid string " + name + ".");
        return value.GetString()!;
    }

    private sealed class WireLines(Stream stream)
    {
        private readonly byte[] buffer = new byte[8192];
        private int offset, available;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        public async Task<string?> ReadAsync(CancellationToken token)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (offset == available)
                {
                    available = await stream.ReadAsync(buffer, token).ConfigureAwait(false); offset = 0;
                    if (available == 0) return line.Length == 0 ? null : Decode(line);
                }
                int end = Array.IndexOf(buffer, (byte)'\n', offset, available - offset);
                int count = (end < 0 ? available : end) - offset;
                if (count > LineLimit - line.Length) throw Invalid("Wire line exceeds 10 MiB.");
                line.Write(buffer, offset, count); offset += count;
                if (end >= 0) { offset++; return Decode(line); }
            }
        }

        private static string Decode(MemoryStream line)
        {
            int length = checked((int)line.Length);
            var bytes = line.GetBuffer();
            if (length > 0 && bytes[length - 1] == '\r') length--;
            return Utf8.GetString(bytes, 0, length);
        }
    }
}
