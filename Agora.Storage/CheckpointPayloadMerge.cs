using System.Text.Json.Nodes;

namespace Agora.Storage;

// Folds a streaming checkpoint patch into a stored message payload. The durable
// write and the in-memory display update must produce byte-identical payloads.
public static class CheckpointPayloadMerge
{
    public static string Merge(string messageJson, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(messageJson);
        ArgumentNullException.ThrowIfNull(patch);
        var root = JsonNode.Parse(messageJson)!.AsObject();
        foreach (var field in patch.Element.EnumerateObject())
            root[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        return root.ToJsonString();
    }
}
