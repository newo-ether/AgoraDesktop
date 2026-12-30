using System.Collections.Immutable;
using System.Text.Json;

namespace Agora.Providers;

public sealed class OllamaStream : IProviderStreamDecoder
{
    private readonly List<ProviderToolCall> calls = [];
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    public bool IsClosed { get; private set; }
    bool IProviderStreamDecoder.HasSemanticTerminal => IsClosed;
    public IReadOnlyList<ProviderStreamEvent> Accept(string payload)
    {
        if (IsClosed) return [];
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
                return Fail(new(ProviderFailureKind.Api, error.ValueKind == JsonValueKind.String ? error.GetString()! : "The Ollama Provider reported an error."));
            var events = new List<ProviderStreamEvent> { new ProviderStreamEvent.Metadata(root) };
            if (root.TryGetProperty("message", out var message))
            {
                if (message.TryGetProperty("content", out var text) && text.GetString() is { Length: > 0 } value) events.Add(new ProviderStreamEvent.TextDelta(value));
                if (message.TryGetProperty("thinking", out var thought) && thought.GetString() is { Length: > 0 } thinking) events.Add(new ProviderStreamEvent.ThoughtDelta(thinking));
                if (message.TryGetProperty("tool_calls", out var tools))
                    foreach (var tool in tools.EnumerateArray())
                    {
                        if (calls.Count >= 1024) throw new JsonException("Too many Ollama calls.");
                        var function = tool.GetProperty("function");
                        var name = function.GetProperty("name").GetString()!;
                        var args = function.GetProperty("arguments");
                        var id = tool.TryGetProperty("id", out var wireId) && !string.IsNullOrWhiteSpace(wireId.GetString()) ? wireId.GetString()! : "ollama_call_" + Guid.NewGuid().ToString("N");
                        if (args.ValueKind != JsonValueKind.Object || args.GetRawText().Length > 1_048_576 || !ids.Add(id) ||
                            !System.Text.RegularExpressions.Regex.IsMatch(name, "\\A[A-Za-z0-9_-]{1,64}\\z") ||
                            !System.Text.RegularExpressions.Regex.IsMatch(id, "\\A[A-Za-z0-9_-]{1,128}\\z")) throw new JsonException("Invalid Ollama call.");
                        var call = new ProviderToolCall("ollama_" + calls.Count, id, name, args.GetRawText(), tool);
                        calls.Add(call);
                        events.Add(new ProviderStreamEvent.ToolCallUpdate(call));
                    }
            }
            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
            {
                var reason = root.TryGetProperty("done_reason", out var why) ? why.GetString() : null;
                if (reason is "length" or "max_tokens" or "max_output_tokens")
                {
                    events.AddRange(Fail(new(ProviderFailureKind.Api, "The Ollama output was truncated by its token limit.")));
                    return events;
                }
                long Count(string field) => root.TryGetProperty(field, out var number) && number.TryGetInt64(out var n) && n >= 0 ? n : 0;
                events.Add(new ProviderStreamEvent.Usage(JsonSerializer.SerializeToElement(new
                { prompt_tokens = Count("prompt_eval_count"), completion_tokens = Count("eval_count"), total_tokens = Count("prompt_eval_count") + Count("eval_count") })));
                if (calls.Count != 0) events.Add(new ProviderStreamEvent.ToolCallsReady(calls.ToImmutableArray()));
                IsClosed = true;
                events.Add(new ProviderStreamEvent.Completed(reason ?? "done"));
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { return Fail(new(ProviderFailureKind.Protocol, "The server response could not be read.")); }
    }
    public IReadOnlyList<ProviderStreamEvent> Complete() => IsClosed ? [] : Fail(new(ProviderFailureKind.Protocol, "The Ollama stream ended before done=true.", RetryableTransport: true));
    public IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure)
    {
        if (IsClosed) return [];
        IsClosed = true;
        return [new ProviderStreamEvent.Failed(failure)];
    }
}
