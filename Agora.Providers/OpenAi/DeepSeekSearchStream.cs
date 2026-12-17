using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

// The server owns these calls. No part of this decoder creates a ProviderToolCall.
internal sealed class DeepSeekSearchStream
{
    private readonly Dictionary<string, JsonElement> actions = new(StringComparer.Ordinal);
    private readonly HashSet<string> finished = new(StringComparer.Ordinal);
    private readonly StringBuilder answer = new(), thought = new();
    private readonly Dictionary<string, HashSet<(int Start, int End)>> seen = new(StringComparer.Ordinal);

    internal bool Accept(JsonElement choice, List<ProviderStreamEvent> output)
    {
        int before = output.Count;
        var delta = Property(choice, "delta");
        answer.Append(Text(delta, "content"));
        thought.Append(Text(delta, "reasoning_content"));
        var progress = Property(choice, "server_tool_event");
        switch (Text(progress, "type"))
        {
            case "step_reasoning_done": thought.Clear(); break;
            case "call_started": Publish(Property(progress, "call"), false, output); break;
            case "call_completed": Publish(Property(progress, "call"), true, output); break;
        }

        var steps = Property(delta, "server_tool_calls");
        bool replay = false;
        if (steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
                foreach (var call in List(step, "calls"))
                    if (Text(call, "type") == "deepseek_web_search" && Text(call, "id") is { Length: > 0 })
                    {
                        replay = true;
                        Publish(call, true, output);
                    }
        }
        var annotations = Property(delta, "annotations");
        var citations = new JsonArray();
        if (annotations.ValueKind == JsonValueKind.Array)
        {
            var text = answer.ToString();
            foreach (var annotation in annotations.EnumerateArray().Take(99))
            {
                if (Text(annotation, "type") != "url_citation") continue;
                var source = Property(annotation, "url_citation");
                if (SafeUrl(source) is not { Length: <= 4096 } url) continue;
                if (!seen.TryGetValue(url, out var anchors))
                {
                    if (seen.Count >= 99) continue;
                    seen.Add(url, anchors = []);
                }
                if (anchors.Count >= 32) continue;
                var title = Text(source, "title");
                if (title?.Length > 512) title = title[..(char.IsHighSurrogate(title[511]) ? 511 : 512)];
                var citation = new JsonObject { ["provider"] = "deepseek", ["url"] = url, ["title"] = title };
                if (int.TryParse(Text(source, "start_index"), out int first) && int.TryParse(Text(source, "end_index"), out int last)
                    && first >= 0 && last > first && last <= text.Length)
                {
                    int i = 0, offset = 0, start = 0;
                    foreach (var rune in text.EnumerateRunes())
                    {
                        if (i == first) start = offset;
                        offset += rune.Utf16SequenceLength;
                        if (++i == last)
                        {
                            if (offset - start > 4096) break;
                            citation["start"] = start;
                            citation["end"] = offset;
                            citation["text"] = text[start..offset];
                            break;
                        }
                    }
                }
                if (anchors.Add((citation["start"]?.GetValue<int>() ?? -1, citation["end"]?.GetValue<int>() ?? -1)))
                    citations.Add(citation);
            }
        }
        if (replay || citations.Count > 0)
        {
            var state = new JsonObject();
            if (replay)
            {
                state["server_tool_calls"] = JsonNode.Parse(steps.GetRawText());
                state["reasoning_content"] = thought.ToString();
            }
            if (citations.Count != 0) state["citations"] = citations;
            output.Add(new ProviderStreamEvent.ProtocolItem(JsonSerializer.SerializeToElement(state)));
        }
        return output.Count != before && actions.Count != 0;
    }

    private void Publish(JsonElement call, bool terminal, List<ProviderStreamEvent> events)
    {
        string? id = Text(call, "id");
        if (string.IsNullOrWhiteSpace(id) || (!terminal && finished.Contains(id))) return;
        if (Text(call, "type") == "deepseek_web_search" && Property(call, "action") is { ValueKind: JsonValueKind.Object } action)
            actions[id] = action.Clone();
        if (!actions.TryGetValue(id, out var selected)) return;
        var args = JsonNode.Parse(selected.GetRawText())!.AsObject();
        string query = string.Join(", ", List(selected, "queries").Select(q => q.ToString()));
        args["query"] = query.Length == 0 ? Text(selected, "url") ?? "" : query;
        bool failed = Text(call, "status") == "failed" || Property(call, "error").ValueKind == JsonValueKind.Object;
        var results = new JsonArray();
        var sources = List(call, "sources").Append(Property(call, "page"));
        foreach (var source in sources)
            if (SafeUrl(source) is { } url)
                results.Add(new JsonObject
                {
                    ["url"] = url, ["title"] = Text(source, "title") ?? url, ["snippet"] = Text(source, "snippet")
                });
        if (terminal) finished.Add(id);
        events.Add(new ProviderStreamEvent.HostedTool(JsonSerializer.SerializeToElement(new
        {
            id = "deepseek:" + id, provider = "DeepSeek", arguments = args, results,
            status = failed ? "failed" : terminal ? "completed" : "in_progress",
            error = failed ? Text(Property(call, "error"), "code") ?? "failed" : null
        })));
    }

    private static string? SafeUrl(JsonElement obj) =>
        Text(obj, "url") is { } raw && Uri.TryCreate(raw, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && url.UserInfo.Length == 0 ? raw : null;
    private static JsonElement Property(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement obj, string key) =>
        Property(obj, key) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value ? value.ToString() : null;
    private static IEnumerable<JsonElement> List(JsonElement obj, string key) =>
        Property(obj, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];
}
