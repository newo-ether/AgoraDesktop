using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;
namespace Agora.Runtime.Tests;
public sealed class WebJsonPatchTests
{
    private static JsonNode? Node(string json) => JsonNode.Parse(json);
    private static string Encode(JsonNode? node) => node is null ? "null" : node.ToJsonString();
    // Mirrors applyStreamingPatch in assets/webui/sync.js.
    private static JsonNode? Apply(JsonNode? baseline, JsonObject patch)
    {
        if (patch.TryGetPropertyValue("v", out var replacement)) return replacement?.DeepClone();
        if (patch.TryGetPropertyValue("a", out var suffix))
            return JsonValue.Create((baseline?.GetValue<string>() ?? "") + suffix!.GetValue<string>());
        if (patch.TryGetPropertyValue("l", out var size))
        {
            var source = baseline as JsonArray;
            var list = new JsonArray();
            for (int index = 0; index < size!.GetValue<int>(); index++)
                list.Add(source != null && index < source.Count ? source[index]?.DeepClone() : null);
            if (patch.TryGetPropertyValue("i", out var entries) && entries is JsonObject map)
            {
                foreach (var (key, entry) in map)
                {
                    int index = int.Parse(key, CultureInfo.InvariantCulture);
                    var old = source != null && index < source.Count ? source[index] : null;
                    list[index] = Apply(old, entry!.AsObject());
                }
            }
            return list;
        }
        var result = new JsonObject();
        if (baseline is JsonObject original)
            foreach (var (key, value) in original) result[key] = value?.DeepClone();
        if (patch.TryGetPropertyValue("d", out var deleted) && deleted is JsonArray keys)
            foreach (var key in keys) result.Remove(key!.GetValue<string>());
        if (patch.TryGetPropertyValue("o", out var members) && members is JsonObject map2)
        {
            foreach (var (key, entry) in map2)
            {
                JsonNode? old = baseline is JsonObject sourceObject && sourceObject.TryGetPropertyValue(key, out var existing)
                    ? existing : null;
                result[key] = Apply(old, entry!.AsObject());
            }
        }
        return result;
    }
    private static void AssertRoundTrip(string previous, string next, string expectedPatch)
    {
        var before = Node(previous);
        var after = Node(next);
        var patch = WebJsonPatch.Diff(before, after);
        Assert.NotNull(patch);
        Assert.Equal(expectedPatch, Encode(patch));
        Assert.Equal(Encode(after), Encode(Apply(before, patch!)));
    }
    [Fact]
    public void IdenticalFramesProduceNoPatch()
    {
        Assert.Null(WebJsonPatch.Diff(
            Node("""{"id":"m1","text":"same","blocks":[{"t":"x"}],"extra":null}"""),
            Node("""{"id":"m1","text":"same","blocks":[{"t":"x"}],"extra":null}""")));
        Assert.Null(WebJsonPatch.Diff(null, null));
        Assert.Null(WebJsonPatch.Diff(Node("\"text\""), Node("\"text\"")));
        Assert.Null(WebJsonPatch.Diff(Node("[1,2]"), Node("[1,2]")));
    }
    [Fact]
    public void GrowingStringsTravelAsSuffixes() =>
        AssertRoundTrip("""{"text":"Hel"}""", """{"text":"Hello"}""", """{"o":{"text":{"a":"lo"}}}""");
    [Fact]
    public void ChangedOrShrunkStringsReplaceTheValue()
    {
        AssertRoundTrip("""{"text":"Hello"}""", """{"text":"Hallo"}""", """{"o":{"text":{"v":"Hallo"}}}""");
        AssertRoundTrip("""{"text":"Hello"}""", """{"text":"Hel"}""", """{"o":{"text":{"v":"Hel"}}}""");
    }
    [Fact]
    public void ObjectsPatchMembersAndDeleteMissingKeys() =>
        AssertRoundTrip("""{"a":1,"b":2}""", """{"a":1,"c":3}""", """{"o":{"c":{"v":3}},"d":["b"]}""");
    [Fact]
    public void GrowingListsResizeAndPatchAppendedEntries() =>
        AssertRoundTrip("""{"segments":[{"text":"A"}]}""", """{"segments":[{"text":"AB"},{"text":"B"}]}""",
            """{"o":{"segments":{"l":2,"i":{"0":{"o":{"text":{"a":"B"}}},"1":{"v":{"text":"B"}}}}}}""");
    [Fact]
    public void ShrinkingListsDropTailEntries() =>
        AssertRoundTrip("""[1,2,3]""", """[1,2]""", """{"l":2}""");
    [Fact]
    public void NullMembersSwitchToValuesAndBack()
    {
        AssertRoundTrip("""{"error":null}""", """{"error":"boom"}""", """{"o":{"error":{"v":"boom"}}}""");
        AssertRoundTrip("""{"error":"boom"}""", """{"error":null}""", """{"o":{"error":{"v":null}}}""");
    }
    [Fact]
    public void ShapeChangesReplaceWholeValue()
    {
        AssertRoundTrip("""{"x":1}""", """["x"]""", """{"v":["x"]}""");
        AssertRoundTrip("""true""", """0""", """{"v":0}""");
        AssertRoundTrip("""{"x":1}""", """null""", """{"v":null}""");
    }
    [Fact]
    public void StreamingFrameSequenceReconstructsEverySnapshot()
    {
        var frames = new[]
        {
            """{"id":"m1","status":"GENERATING","presentation":{"blocks":[{"type":"answer","text":{"markdown":"Pri","math":[],"sourceMap":[],"citations":[]}}],"detail":{"values":[]},"errorBarText":null}}""",
            """{"id":"m1","status":"GENERATING","presentation":{"blocks":[{"type":"answer","text":{"markdown":"Printed","math":[],"sourceMap":[],"citations":[]}}],"detail":{"values":[{"text":"out"}]},"errorBarText":null}}""",
            """{"id":"m1","status":"GENERATING","presentation":{"blocks":[{"type":"answer","text":{"markdown":"Printed","math":[],"sourceMap":[],"citations":[]}},{"type":"thought","text":{"markdown":"hm","math":[],"sourceMap":[],"citations":[]}}],"detail":{"values":[{"text":"out"}]},"errorBarText":null}}""",
            """{"id":"m1","status":"SUCCESS","presentation":{"blocks":[{"type":"answer","text":{"markdown":"Printed","math":[],"sourceMap":[],"citations":[]}},{"type":"thought","text":{"markdown":"hm","math":[],"sourceMap":[],"citations":[]}}],"detail":{"values":[{"text":"output done"}]},"errorBarText":null}}"""
        };
        var frame = Node(frames[0]);
        foreach (string next in frames.Skip(1))
        {
            var target = Node(next);
            var patch = WebJsonPatch.Diff(frame, target);
            Assert.NotNull(patch);
            // Each patch stays smaller than resending the frame it replaces.
            Assert.True(Encode(patch).Length < Encode(target).Length);
            frame = Apply(frame, patch!);
            Assert.Equal(Encode(target), Encode(frame));
        }
    }
}
