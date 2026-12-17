using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class ToolRoundProjectionTests
{
    private static StoredMessage Row(string id, string? parent, object[] parts, string run = "run",
        string chat = "chat", StoredMessageStatus status = StoredMessageStatus.Success) =>
        new(id, chat, parent, run, 0, id.StartsWith("result_") ? StoredMessageRole.User : StoredMessageRole.Model,
            status, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(new { segments = parts })));

    private static DurableGraphSnapshot Graph(params StoredMessage[] rows) =>
        new(new StoredConversation("chat", "Example", null, 1, 1), [], rows, [], []);

    private static object Reference(string id) => new { type = "tool", toolRoundId = "tool_" + id, toolCallId = id };

    private static object Call(string id) => new
    {
        type = "tool", toolCallId = id, toolArgs = "{}", toolResult = "result " + id,
        toolImages = new[] { new { path = "image.png" } }, responseOutputItems = "private"
    };

    [Fact]
    public void TwoHiddenRoundsResolveInOrderOnStoppedAnswerWithoutChangingThePersistedReferences()
    {
        var answer = Row("answer", null, [new { type = "thought" }, Reference("a"),
            new { type = "thought" }, Reference("b"), new { type = "answer", content = "final" }],
            status: StoredMessageStatus.Stopped);
        var graph = Graph(answer, Row("tool_a", "answer", [Call("a")]), Row("result_a", "tool_a", []),
            Row("tool_b", "result_a", [Call("b")]), Row("result_b", "tool_b", []));
        Assert.Same(answer, Assert.Single(DesktopRuntime.SelectedMessages(graph).Where(DesktopRuntime.IsVisibleMessage)));
        Assert.Same(answer, DesktopRuntime.MessageActionAnchor(graph, answer));
        var display = DesktopRuntime.ResolveDisplayMessage(graph, answer);
        var parts = display.Payload.Element.GetProperty("segments");
        Assert.Equal(5, parts.GetArrayLength());
        Assert.Equal("{}", parts[1].GetProperty("toolArgs").GetString());
        Assert.Equal("result a", parts[1].GetProperty("toolResult").GetString());
        Assert.Equal("result b", parts[3].GetProperty("toolResult").GetString());
        Assert.Equal("image.png", parts[3].GetProperty("toolImages")[0].GetProperty("path").GetString());
        Assert.Equal("final", parts[4].GetProperty("content").GetString());
        Assert.DoesNotContain("private", display.Payload.Json);
        Assert.DoesNotContain("toolResult", answer.Payload.Json);
    }

    [Fact]
    public void InvalidOrAmbiguousReferencesNeverSubstituteToolData()
    {
        var answer = Row("answer", null, [Reference("a")]);
        foreach (var round in new[] {
            Row("tool_a", "answer", [Call("a")], run: "another"),
            Row("tool_a", "answer", [Call("a")], chat: "another"),
            Row("tool_a", "answer", [Call("a")], status: StoredMessageStatus.Error),
            Row("tool_a", "answer", [Call("b")]),
            Row("tool_a", "answer", [Call("a"), Call("a")]) })
            Assert.Same(answer, DesktopRuntime.ResolveDisplayMessage(Graph(answer, round), answer));
    }
}
