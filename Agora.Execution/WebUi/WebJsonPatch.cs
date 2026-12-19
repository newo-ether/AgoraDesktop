using System.Text.Json.Nodes;

namespace Agora.Execution;

// Android WebJsonPatch.kt webJsonPatch, applied by applyStreamingPatch in assets/webui/sync.js.
// A streamed reply mostly grows at the tail of its strings and lists, so the browser receives the
// appended part instead of the whole message on every snapshot.
//
// Patch nodes:
// - {"v": value} replaces the value;
// - {"a": "suffix"} appends to a string;
// - {"o": {key: patch}, "d": [key]} patches object members and deletes absent ones;
// - {"l": size, "i": {"index": patch}} resizes a list and patches the listed entries.
//
// Returns null when next equals previous.
internal static class WebJsonPatch
{
    public static JsonObject? Diff(JsonNode? previous, JsonNode? next)
    {
        if (previous is JsonObject oldObject && next is JsonObject newObject) return ObjectPatch(oldObject, newObject);
        if (previous is JsonArray oldArray && next is JsonArray newArray) return ArrayPatch(oldArray, newArray);
        if (previous is null or JsonValue && next is null or JsonValue) return PrimitivePatch(previous, next);
        return Replace(next);
    }

    private static JsonObject? ObjectPatch(JsonObject previous, JsonObject next)
    {
        JsonObject? members = null;
        foreach (var (key, value) in next)
        {
            JsonObject? patch = previous.TryGetPropertyValue(key, out var old) ? Diff(old, value) : Replace(value);
            if (patch is null) continue;
            members ??= [];
            members[key] = patch;
        }
        List<string>? deleted = null;
        foreach (var (key, _) in previous)
            if (!next.ContainsKey(key)) (deleted ??= []).Add(key);
        if (members is null && deleted is null) return null;
        var result = new JsonObject();
        if (members is not null) result["o"] = members;
        if (deleted is not null)
        {
            var keys = new JsonArray();
            foreach (string key in deleted) keys.Add(key);
            result["d"] = keys;
        }
        return result;
    }

    private static JsonObject? ArrayPatch(JsonArray previous, JsonArray next)
    {
        JsonObject? entries = null;
        for (int index = 0; index < next.Count; index++)
        {
            JsonObject? patch = index < previous.Count ? Diff(previous[index], next[index]) : Replace(next[index]);
            if (patch is null) continue;
            entries ??= [];
            entries[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = patch;
        }
        if (entries is null && previous.Count == next.Count) return null;
        var result = new JsonObject { ["l"] = next.Count };
        if (entries is not null) result["i"] = entries;
        return result;
    }

    private static JsonObject? PrimitivePatch(JsonNode? previous, JsonNode? next)
    {
        if (JsonNode.DeepEquals(previous, next)) return null;
        if (previous is JsonValue before && next is JsonValue after &&
            before.TryGetValue<string>(out var old) && after.TryGetValue<string>(out var value) &&
            value.Length > old.Length && value.StartsWith(old, StringComparison.Ordinal))
            return new JsonObject { ["a"] = value[old.Length..] };
        return Replace(next);
    }

    private static JsonObject Replace(JsonNode? value) => new() { ["v"] = value?.DeepClone() };
}
