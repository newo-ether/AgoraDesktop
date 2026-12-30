using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

// Responses terminal proof and output identities stay separate from Chat's finish/DONE rules.
public sealed class OpenAiResponsesStream : IProviderStreamDecoder
{
    private sealed class Item(JsonElement data)
    {
        public JsonElement Data = data.Clone();
        public string Arguments = String(data, "arguments");
        public bool Done;
    }
    private readonly SortedDictionary<int, Item> items = [];
    private readonly HashSet<string> itemIds = new(StringComparer.Ordinal);
    private int? sequence;
    private string? summaryPart;
    private bool hasOutput;
    public bool IsClosed { get; private set; }
    bool IProviderStreamDecoder.HasSemanticTerminal => IsClosed;

    public IReadOnlyList<ProviderStreamEvent> Accept(string payload)
    {
        if (IsClosed) return [];
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Require(root.ValueKind == JsonValueKind.Object);
            Require(root.TryGetProperty("sequence_number", out var number));
            {
                int next = number.GetInt32();
                Require(next >= 0 && (sequence is null || next > sequence));
                sequence = next;
            }
            var events = new List<ProviderStreamEvent> { new ProviderStreamEvent.Metadata(root) };
            switch (String(root, "type"))
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    var text = String(root, "delta");
                    if (text.Length != 0) events.Add(new ProviderStreamEvent.TextDelta(text));
                    hasOutput |= !string.IsNullOrWhiteSpace(text);
                    break;
                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    var thought = String(root, "delta");
                    var part = Index(root) + ":" + (root.TryGetProperty("summary_index", out var summary) ? summary.GetInt32() : 0);
                    if (thought.Length != 0)
                    {
                        events.Add(new ProviderStreamEvent.ThoughtDelta((summaryPart is not null && part != summaryPart ? "\n\n" : "") + thought));
                        summaryPart = part;
                    }
                    hasOutput |= !string.IsNullOrWhiteSpace(thought);
                    break;
                case "response.output_item.added":
                    int index = Index(root);
                    var added = root.GetProperty("item");
                    Require(!items.ContainsKey(index) && items.Count < 1024 && itemIds.Add(Required(added, "id")));
                    var item = new Item(added);
                    items.Add(index, item);
                    if (String(added, "type") == "function_call") events.Add(Update(index, item));
                    if (String(added, "type") == "web_search_call") { events.Add(new ProviderStreamEvent.HostedTool(added)); hasOutput = true; }
                    break;
                case "response.function_call_arguments.delta":
                case "response.function_call_arguments.done":
                    var call = Find(root);
                    Require(!call.Done && String(call.Data, "type") == "function_call");
                    var fragment = String(root, String(root, "type").EndsWith(".done", StringComparison.Ordinal) ? "arguments" : "delta");
                    if (fragment.Length != 0)
                    {
                        if (String(root, "type").EndsWith(".done", StringComparison.Ordinal))
                        {
                            Require(fragment.StartsWith(call.Arguments, StringComparison.Ordinal));
                            call.Arguments = fragment;
                        }
                        else if (call.Arguments != fragment)
                            call.Arguments = fragment.StartsWith(call.Arguments, StringComparison.Ordinal) ? fragment : call.Arguments + fragment;
                    }
                    Require(call.Arguments.Length <= 1_048_576);
                    events.Add(Update(IndexFor(root), call));
                    break;
                case "response.output_item.done":
                    var completed = Find(root);
                    Require(!completed.Done);
                    var done = root.GetProperty("item");
                    Require(Required(done, "id") == Required(completed.Data, "id") && String(done, "type") == String(completed.Data, "type"));
                    completed.Data = done.Clone();
                    if (String(done, "type") == "function_call")
                    {
                        var arguments = String(done, "arguments");
                        Require(arguments.StartsWith(completed.Arguments, StringComparison.Ordinal));
                        completed.Arguments = arguments;
                        events.Add(Update(IndexFor(root), completed));
                    }
                    completed.Done = true;
                    if (String(done, "type") is "reasoning" or "function_call" or "web_search_call")
                        events.Add(new ProviderStreamEvent.ProtocolItem(done));
                    if (String(done, "type") == "web_search_call") events.Add(new ProviderStreamEvent.HostedTool(done));
                    break;
                case "response.completed":
                    var response = root.GetProperty("response");
                    Require(String(response, "status") == "completed" && items.Values.All(item => item.Done));
                    if (response.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        events.Add(new ProviderStreamEvent.Usage(Usage(usage)));
                    var calls = items.Where(pair => String(pair.Value.Data, "type") == "function_call")
                        .Select(pair => FinalCall(pair.Key, pair.Value)).ToImmutableArray();
                    Require(calls.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() == calls.Length);
                    if (calls.Length > 0) events.Add(new ProviderStreamEvent.ToolCallsReady(calls));
                    Require(hasOutput || calls.Length > 0);
                    IsClosed = true;
                    events.Add(new ProviderStreamEvent.Completed("completed"));
                    break;
                case "response.failed":
                case "response.incomplete":
                    var failed = root.GetProperty("response");
                    return Fail(new(ProviderFailureKind.Api, failed.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
                        ? ProviderHttpError.Parse(200, error.GetRawText()).Message :
                        String(root, "type") == "response.incomplete" ? "The Provider output was incomplete." : "The Provider response failed."));
                case "error": return Fail(ProviderHttpError.Parse(200, payload) with { HttpStatus = null });
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return Fail(new(ProviderFailureKind.Protocol, "The server response could not be read."));
        }
    }

    public IReadOnlyList<ProviderStreamEvent> Complete() => IsClosed ? [] :
        Fail(new(ProviderFailureKind.Protocol, "The Provider stream ended without a terminal marker.", RetryableTransport: true));
    public IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure)
    {
        if (IsClosed) return [];
        IsClosed = true;
        return [new ProviderStreamEvent.Failed(failure)];
    }
    private int IndexFor(JsonElement root)
    {
        if (root.TryGetProperty("output_index", out var index)) return index.GetInt32();
        var id = root.TryGetProperty("item", out var item) ? Required(item, "id") : Required(root, "item_id");
        return items.Single(pair => String(pair.Value.Data, "id") == id).Key;
    }
    private Item Find(JsonElement root)
    {
        Require(items.TryGetValue(IndexFor(root), out var item));
        if (root.TryGetProperty("item_id", out var id)) Require(id.GetString() == Required(item!.Data, "id"));
        return item!;
    }
    private static int Index(JsonElement root) => root.TryGetProperty("output_index", out var index) && index.TryGetInt32(out var value) && value >= 0
        ? value : throw new JsonException("Missing output index.");
    private static ProviderStreamEvent.ToolCallUpdate Update(int index, Item item) => new(new(
        Required(item.Data, "id"), String(item.Data, "call_id"), String(item.Data, "name"), item.Arguments, item.Data));
    private static ProviderToolCall FinalCall(int index, Item item)
    {
        var call = Update(index, item).Call;
        using var arguments = JsonDocument.Parse(call.Arguments);
        Require(arguments.RootElement.ValueKind == JsonValueKind.Object &&
            System.Text.RegularExpressions.Regex.IsMatch(call.Id ?? "", "\\A[A-Za-z0-9_-]{1,128}\\z") &&
            System.Text.RegularExpressions.Regex.IsMatch(call.Name, "\\A[A-Za-z0-9_-]{1,64}\\z"));
        return call;
    }
    private static JsonElement Usage(JsonElement usage)
    {
        var result = new JsonObject();
        foreach (var (source, target) in new[] { ("input_tokens", "prompt_tokens"), ("output_tokens", "completion_tokens"),
            ("total_tokens", "total_tokens"), ("cache_write_tokens", "cache_write_tokens"),
            ("input_tokens_details", "prompt_tokens_details"), ("output_tokens_details", "completion_tokens_details") })
            if (usage.TryGetProperty(source, out var field)) result[target] = JsonNode.Parse(field.GetRawText());
        // The Responses detail supersedes the legacy counter, including a reported zero.
        // Normalize here so ordinary Chat and Anthropic retain their own precedence.
        if (usage.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("cache_write_tokens", out var writes) && writes.ValueKind == JsonValueKind.Number &&
            writes.TryGetInt64(out long count))
            result["cache_write_tokens"] = count;
        return JsonSerializer.SerializeToElement(result);
    }
    private static string String(JsonElement root, string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
    private static string Required(JsonElement root, string name) => !string.IsNullOrWhiteSpace(String(root, name)) ? String(root, name) : throw new JsonException("Missing item identity.");
    private static void Require(bool valid) { if (!valid) throw new JsonException("Invalid Responses stream shape."); }
}
