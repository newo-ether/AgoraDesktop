using System.Text;
using System.Text.Json;

namespace Agora.Execution;

// Offline default for arbitrary compatible endpoints; never calibrated from reported usage.
public static class ContextTokenEstimate
{
    public static int CountText(string text)
    {
        long count = 0;
        int run = 0;
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            if (current < 128)
            {
                if (char.IsAsciiLetterOrDigit(current)) { run++; continue; }
                count += (run + 3L) / 4;
                run = 0;
                if (!char.IsWhiteSpace(current)) count++;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out int consumed);
            if (consumed <= 0) { consumed = 1; rune = Rune.ReplacementChar; }
            index += consumed - 1;
            count += (run + 3L) / 4;
            run = 0;
            if (!Rune.IsWhiteSpace(rune)) count++;
        }
        return (int)Math.Min(int.MaxValue, count + (run + 3L) / 4);
    }

    public static int CountRequest(JsonElement payload, JsonElement? tools = null)
    {
        long count = 0;
        foreach (var message in payload.GetProperty(payload.TryGetProperty("messages", out _) ? "messages" : "input").EnumerateArray())
        {
            count += 8;
            if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                count += CountText(content.GetString()!);
            if (content.ValueKind == JsonValueKind.Array)
                foreach (var part in content.EnumerateArray())
                {
                    string? type = part.GetProperty("type").GetString();
                    if (type is "text" or "input_text" or "output_text") count += CountText(part.GetProperty("text").GetString()!);
                    else if (type is "image_url" or "input_image") count += 1024;
                }
            if (message.TryGetProperty("type", out var kind) && kind.GetString() == "function_call")
                count += 16L + CountText(message.GetRawText());
            else if (message.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String)
                count += CountText(output.GetString()!);
            if (message.TryGetProperty("tool_calls", out var calls))
                foreach (var call in calls.EnumerateArray()) count += 16L + CountText(call.GetRawText());
        }
        if (tools.HasValue)
            foreach (var tool in tools.Value.EnumerateArray()) count += 16L + CountText(tool.GetRawText());
        return (int)Math.Min(int.MaxValue, (count * 11 + 9) / 10);
    }
}

internal sealed record PreparedGuidance(DirectSendRequest Request, Func<ExecutionContext, Task<ExecutionOutcome>> Worker);
