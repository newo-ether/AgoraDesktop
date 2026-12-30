using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

public sealed class AnthropicStream : IProviderStreamDecoder
{
    private sealed class Block(JsonElement data)
    {
        public JsonObject Data = JsonNode.Parse(data.GetRawText())!.AsObject();
        public StringBuilder Arguments = new();
        public bool Done;
    }
    private readonly SortedDictionary<int, Block> blocks = [];
    private readonly HashSet<string> toolIds = new(StringComparer.Ordinal);
    private readonly JsonObject usage = [];
    private string? stopReason;
    private bool messageStop;
    public bool IsClosed { get; private set; }
    public bool HasSemanticTerminal => messageStop || stopReason is not null;

    public IReadOnlyList<ProviderStreamEvent> Accept(string payload)
    {
        if (IsClosed) return [];
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return Fail(ProviderHttpError.Parse(200, payload) with { HttpStatus = null });
            var events = new List<ProviderStreamEvent> { new ProviderStreamEvent.Metadata(root) };
            switch (String(root, "type"))
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var message) && message.TryGetProperty("usage", out var initial)) ReadUsage(initial, events);
                    break;
                case "content_block_start":
                    Require(!HasSemanticTerminal);
                    int index = root.GetProperty("index").GetInt32();
                    Require(index >= 0 && blocks.Count < 1024 && !blocks.ContainsKey(index));
                    var data = root.GetProperty("content_block");
                    var block = new Block(data);
                    blocks.Add(index, block);
                    switch (String(data, "type"))
                    {
                        case "tool_use":
                            Require(toolIds.Add(String(data, "id")));
                            if (data.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Any())
                                block.Arguments.Append(input.GetRawText());
                            events.Add(Update(index, block));
                            break;
                        case "text": if (String(data, "text").Length > 0) events.Add(new ProviderStreamEvent.TextDelta(String(data, "text"))); break;
                        case "thinking": if (String(data, "thinking").Length > 0) events.Add(new ProviderStreamEvent.ThoughtDelta(String(data, "thinking"))); break;
                        case "redacted_thinking": break;
                        default: throw new JsonException("Unsupported Anthropic block.");
                    }
                    break;
                case "content_block_delta":
                    int deltaIndex = root.GetProperty("index").GetInt32();
                    Require(blocks.TryGetValue(deltaIndex, out var current) && !current.Done);
                    var delta = root.GetProperty("delta");
                    var kind = String(delta, "type");
                    var blockType = current!.Data["type"]!.GetValue<string>();
                    switch (kind)
                    {
                        case "text_delta":
                            Require(blockType == "text");
                            var text = String(delta, "text");
                            Append(current, "text", text);
                            if (text.Length > 0) events.Add(new ProviderStreamEvent.TextDelta(text));
                            break;
                        case "thinking_delta":
                            Require(blockType == "thinking");
                            var thought = String(delta, "thinking");
                            Append(current, "thinking", thought);
                            if (thought.Length > 0) events.Add(new ProviderStreamEvent.ThoughtDelta(thought));
                            break;
                        case "signature_delta":
                            Require(blockType == "thinking");
                            Append(current, "signature", String(delta, "signature"));
                            break;
                        case "input_json_delta":
                            Require(blockType == "tool_use");
                            current.Arguments.Append(String(delta, "partial_json"));
                            Require(current.Arguments.Length <= 1_048_576);
                            events.Add(Update(deltaIndex, current));
                            break;
                        case "citations_delta": break;
                        default: throw new JsonException("Unsupported Anthropic delta.");
                    }
                    break;
                case "content_block_stop":
                    int stopIndex = root.GetProperty("index").GetInt32();
                    Require(blocks.TryGetValue(stopIndex, out var stopped) && !stopped.Done);
                    stopped!.Done = true;
                    var stoppedType = stopped.Data["type"]!.GetValue<string>();
                    if (stoppedType == "tool_use")
                    {
                        var call = FinalCall(stopIndex, stopped);
                        stopped.Data["input"] = JsonNode.Parse(call.Arguments);
                        events.Add(new ProviderStreamEvent.ToolCallUpdate(call));
                    }
                    if (stoppedType is "thinking" or "redacted_thinking")
                    {
                        if (stoppedType == "thinking") Require(!string.IsNullOrWhiteSpace(stopped.Data["signature"]?.GetValue<string>()));
                        events.Add(new ProviderStreamEvent.ProtocolItem(JsonSerializer.SerializeToElement(stopped.Data)));
                    }
                    break;
                case "message_delta":
                    if (root.TryGetProperty("delta", out var terminal) && terminal.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                        stopReason = reason.GetString();
                    if (root.TryGetProperty("usage", out var finalUsage)) ReadUsage(finalUsage, events);
                    break;
                case "message_stop":
                    messageStop = true;
                    events.AddRange(Complete());
                    break;
                case "ping": break;
                case "error": return Fail(new(ProviderFailureKind.Api, "The Anthropic Provider reported an error."));
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException)
        {
            return Fail(new(ProviderFailureKind.Protocol, "The server response could not be read."));
        }
    }

    public IReadOnlyList<ProviderStreamEvent> Complete()
    {
        if (IsClosed) return [];
        if (!HasSemanticTerminal || blocks.Values.Any(block => !block.Done))
            return Fail(new(ProviderFailureKind.Protocol, "The Anthropic stream ended before its message or blocks completed.", RetryableTransport: true));
        if (stopReason is "max_tokens" or "model_context_window_exceeded")
            return Fail(new(ProviderFailureKind.Api, "The Anthropic output was truncated by its token limit."));
        if (stopReason is "refusal" or "pause_turn")
            return Fail(new(ProviderFailureKind.Api, "The Anthropic message did not complete: " + stopReason));
        var calls = blocks.Where(pair => pair.Value.Data["type"]?.GetValue<string>() == "tool_use")
            .Select(pair => FinalCall(pair.Key, pair.Value)).ToImmutableArray();
        if (stopReason == "tool_use" && calls.Length == 0)
            return Fail(new(ProviderFailureKind.Protocol, "The Anthropic tool terminal has no complete calls."));
        IsClosed = true;
        var events = new List<ProviderStreamEvent>();
        if (calls.Length > 0) events.Add(new ProviderStreamEvent.ToolCallsReady(calls));
        events.Add(new ProviderStreamEvent.Completed(stopReason ?? "message_stop"));
        return events;
    }
    public IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure)
    {
        if (IsClosed) return [];
        IsClosed = true;
        return [new ProviderStreamEvent.Failed(failure)];
    }
    private void ReadUsage(JsonElement value, List<ProviderStreamEvent> events)
    {
        foreach (var name in new[] { "input_tokens", "output_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
            if (value.TryGetProperty(name, out var count) && count.TryGetInt64(out var number) && number >= 0) usage[name] = number;
        long input = Count("input_tokens") + Count("cache_creation_input_tokens") + Count("cache_read_input_tokens");
        events.Add(new ProviderStreamEvent.Usage(JsonSerializer.SerializeToElement(new JsonObject
        {
            ["prompt_tokens"] = input, ["completion_tokens"] = Count("output_tokens"), ["total_tokens"] = input + Count("output_tokens"),
            ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = Count("cache_read_input_tokens"), ["cache_creation_tokens"] = Count("cache_creation_input_tokens") }
        })));
    }
    private long Count(string name) => usage[name]?.GetValue<long>() ?? 0;
    private static void Append(Block block, string field, string text) => block.Data[field] = (block.Data[field]?.GetValue<string>() ?? "") + text;
    private static ProviderStreamEvent.ToolCallUpdate Update(int index, Block block) => new(new("anthropic_" + index,
        block.Data["id"]?.GetValue<string>(), block.Data["name"]?.GetValue<string>() ?? "", block.Arguments.ToString(), JsonSerializer.SerializeToElement(block.Data)));
    private static ProviderToolCall FinalCall(int index, Block block)
    {
        if (block.Arguments.Length == 0) block.Arguments.Append("{}");
        var call = Update(index, block).Call;
        using var arguments = JsonDocument.Parse(call.Arguments);
        Require(arguments.RootElement.ValueKind == JsonValueKind.Object &&
            System.Text.RegularExpressions.Regex.IsMatch(call.Id ?? "", "\\A[A-Za-z0-9_-]{1,128}\\z") &&
            System.Text.RegularExpressions.Regex.IsMatch(call.Name, "\\A[A-Za-z0-9_-]{1,64}\\z"));
        return call;
    }
    private static string String(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    private static void Require(bool valid) { if (!valid) throw new JsonException("Invalid Anthropic stream."); }
}
