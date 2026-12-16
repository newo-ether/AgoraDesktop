using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Providers;

public static class OllamaRequest
{
    public static JsonElement Compile(JsonElement chat)
    {
        var body = JsonNode.Parse(chat.GetRawText())!.AsObject();
        if (body.ContainsKey("frequency_penalty") || body.ContainsKey("presence_penalty") || body.ContainsKey("n") || body.ContainsKey("stream_options"))
            throw new ArgumentException("Configured option is not supported by Ollama.");
        var options = body["options"]?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var (source, target) in new[] { ("temperature", "temperature"), ("top_p", "top_p"), ("max_tokens", "num_predict") })
            if (body.Remove(source, out var value))
            {
                if (options.ContainsKey(target)) throw new ArgumentException("Ollama option has two owners: " + target);
                options[target] = value;
            }
        body["options"] = options;
        if (!body.ContainsKey("think"))
        {
            bool levels = body["model"]!.GetValue<string>().Split('/')[^1].Split(':')[0].Equals("gpt-oss", StringComparison.OrdinalIgnoreCase);
            body["think"] = levels ? JsonValue.Create("medium") : JsonValue.Create(true);
        }
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in body["messages"]!.AsArray().OfType<JsonObject>())
        {
            if (message["content"] is JsonArray parts)
            {
                using var document = JsonDocument.Parse(parts.ToJsonString());
                var texts = new List<string>();
                var images = new JsonArray();
                foreach (var part in document.RootElement.EnumerateArray())
                {
                    if (part.GetProperty("type").GetString() == "text") texts.Add(part.GetProperty("text").GetString()!);
                    else if (part.GetProperty("type").GetString() == "image_url") images.Add(ProviderImageContent.Image(part).Data);
                    else throw new ArgumentException("Unsupported Ollama content part.");
                }
                message["content"] = string.Join("\n\n", texts);
                if (images.Count > 0) message["images"] = images;
            }
            if (message["role"]!.GetValue<string>() == "developer") message["role"] = "system";
            if (message["tool_calls"] is JsonArray batch)
                foreach (var call in batch.OfType<JsonObject>())
                {
                    var function = call["function"]!.AsObject();
                    calls.Add(call["id"]!.GetValue<string>(), function["name"]!.GetValue<string>());
                    function["arguments"] = JsonNode.Parse(function["arguments"]!.GetValue<string>());
                }
            if (message.Remove("tool_call_id", out var id))
            {
                if (!calls.TryGetValue(id!.GetValue<string>(), out var name)) throw new ArgumentException("Ollama result has no call.");
                message["tool_name"] = name;
            }
        }
        return JsonSerializer.SerializeToElement(body);
    }

    internal static void Validate(JsonElement body)
    {
        var validation = JsonNode.Parse(body.GetRawText())!.AsObject();
        var pending = new Queue<(string Id, string Name)>();
        int next = 0;
        foreach (var message in validation["messages"]!.AsArray().OfType<JsonObject>())
        {
            var role = message["role"]!.GetValue<string>();
            if (message["tool_calls"] is JsonArray calls)
                foreach (var call in calls.OfType<JsonObject>())
                {
                    var function = call["function"]!.AsObject();
                    if (function["arguments"] is not JsonObject) throw new ArgumentException("Ollama arguments must be objects.");
                    string id = "ollama_validate_" + next++;
                    call["id"] = id;
                    pending.Enqueue((id, function["name"]!.GetValue<string>()));
                    function["arguments"] = function["arguments"]!.ToJsonString();
                }
            if (role == "tool")
            {
                if (!pending.TryDequeue(out var call) || message["tool_name"]?.GetValue<string>() != call.Name)
                    throw new ArgumentException("Ollama tool result does not match ordered pending calls.");
                message.Remove("tool_name");
                message["tool_call_id"] = call.Id;
            }
        }
        _ = new OpenAiChatRequest(new Uri("http://127.0.0.1/validation"), JsonSerializer.SerializeToElement(validation));
        bool oss = body.GetProperty("model").GetString()!.Split('/').Last().StartsWith("gpt-oss", StringComparison.OrdinalIgnoreCase);
        if (!body.TryGetProperty("think", out var think) || (oss ? think.ValueKind != JsonValueKind.String ||
            think.GetString() is not ("low" or "medium" or "high") : think.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            throw new ArgumentException("Ollama think must match this model's native Boolean or effort control.");
    }
}
