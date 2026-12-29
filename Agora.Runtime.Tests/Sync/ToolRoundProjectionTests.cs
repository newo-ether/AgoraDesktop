using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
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
        Assert.Same(answer, Assert.Single(DesktopRuntime.SelectedMessages(graph), DesktopRuntime.IsVisibleMessage));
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
    public async Task OnlyNativeAskUserAnswersMarkTheRemoteUserRow()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var session = new FiloSession(runtime);
        var reply = MessageSource.AskUserAnswers([new("Release?", "Yes")]);
        foreach (var origin in new[] { reply, null, MessageSource.Task })
        {
            var payload = new { text = reply.AskUserReadableText(), source = MessageSource.Encode(origin) };
            var row = new StoredMessage("row", "chat", null, "run", 0, StoredMessageRole.User,
                StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(payload)));
            var json = JsonSerializer.SerializeToElement(Assert.Single(session.Project(row, null, null)), JsonSerializerOptions.Web);
            Assert.Equal(origin == reply, json.GetProperty("askUserReply").GetBoolean());
            Assert.Equal(reply.AskUserReadableText(), json.GetProperty("text").GetString());
        }
    }

    [Fact]
    public async Task SyncedViewImageOpensTheOriginalOnlyFromItsVisibleMessage()
    {
        var source = SqliteConversationTreeTests.Tree();
        var blob = Assert.Single(source.Blobs!);
        var original = File.ReadAllBytes(blob.Path);
        var tool = source.Messages[1].Detail!.Replace("makeImage", "file_view_image");
        var tree = source with { Runs = [source.Runs[0]], Messages = [
            source.Messages[0] with { Detail = "{}" },
            source.Messages[1] with { Detail = tool },
            source.Messages[2],
            source.Messages[3] with { Detail = JsonSerializer.Serialize(new { segments = new object[] {
                new { type = "thought", content = "Inspect" },
                new { type = "tool", toolRoundId = source.Messages[1].Id, toolCallId = "call1" },
                new { type = "answer", content = "Done" }
            } }) }
        ] };
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var pair = new string('a', 64);
        Assert.True(runtime.Store.ApplySync(pair, tree));
        string id = Assert.Single(runtime.Store.SharedSync(pair)).Key;
        using var session = new FiloSession(runtime);
        var page = JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id }), TestContext.Current.CancellationToken), JsonSerializerOptions.Web);
        var rows = page.GetProperty("messages").EnumerateArray().ToArray();
        var part = Assert.Single(rows, r => r.GetProperty("imageLinks").ValueKind == JsonValueKind.Array &&
            r.GetProperty("imageLinks").GetArrayLength() > 0);
        var message = part.GetProperty("nativeId").GetString();
        Assert.NotEqual(message, part.GetProperty("id").GetString());
        var handle = part.GetProperty("imageLinks")[0].GetString()!;
        Assert.StartsWith("attachment:tool:", handle);
        Assert.True(handle.Length <= 96);
        Assert.DoesNotContain(blob.Hash, page.GetRawText());
        Assert.DoesNotContain("toolImages", page.GetRawText());
        JsonElement Request(string? row, string reference) => JsonSerializer.SerializeToElement(new { id, messageId = row, reference });
        using (var stream = session.OpenAttachment(Request(message, handle)))
        {
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(original, copy.ToArray());
        }
        Assert.Throws<InvalidDataException>(() => session.OpenAttachment(Request(rows[0].GetProperty("id").GetString(), handle)));
        Assert.Throws<InvalidDataException>(() => session.OpenAttachment(Request(message, handle + "x")));
        var graph = runtime.Store.ReadSnapshot(id)!;
        var display = DesktopRuntime.ResolveDisplayMessage(graph, graph.Messages.Single(m => m.Id == message));
        var path = display.Payload.Element.GetProperty("segments")[1].GetProperty("toolImages")[0].GetProperty("path")!;
        File.SetLastWriteTimeUtc(path.GetString()!, DateTime.UtcNow.AddDays(-1));
        Assert.Throws<InvalidDataException>(() => session.OpenAttachment(Request(message, handle)));
    }

    [Fact]
    public async Task PendingApprovalDoesNotClearPreviousToolDetailsOrOverrideAStoppedReply()
    {
        var previous = Row("answer", null, [], status: StoredMessageStatus.Sending);
        var graph = Graph(previous, Row("tool_a", "answer", [Call("a")]));
        var patch = new StreamingCheckpointUpdate("chat", "answer", StoredMessageStatus.ToolCalling,
            new JsonObjectPayload(JsonSerializer.Serialize(new { segments = new[] { Reference("a"),
                new { type = "tool", toolName = "shell_exec", toolState = "running" } } })));
        var merged = patch.ApplyTo(previous)!;
        var current = DesktopRuntime.ResolveDisplayMessage(graph, merged);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var session = new FiloSession(runtime);
        var parts = JsonSerializer.SerializeToElement(session.Project(current, null, null), JsonSerializerOptions.Web);
        Assert.Equal(2, parts.GetArrayLength());
        Assert.Equal("result a", parts[0].GetProperty("activity").GetProperty("result").GetString());
        Assert.Equal("running", parts[1].GetProperty("activity").GetProperty("state").GetString());
        Assert.DoesNotContain("private", parts.GetRawText());
        Assert.Null(patch.ApplyTo(Row("answer", null, [], status: StoredMessageStatus.Stopped)));
        Assert.Null(patch.ApplyTo(Row("answer", null, [], chat: "other", status: StoredMessageStatus.Sending)));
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

    private static string ToolSse(string id, string name, string arguments) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }) + "\n\ndata: [DONE]\n\n";

    private static string TextSse(string content) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content }, finish_reason = "stop" } }
        }) + "\n\ndata: [DONE]\n\n";

    [Fact]
    public async Task MultiRoundToolGenerationUsesSingleVisibleAggregateRowWithSideChainAndResolvesDisplay()
    {
        var token = TestContext.Current.CancellationToken;
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, ct) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, ct);
            var body = Interlocked.Increment(ref pass) switch
            {
                1 => ToolSse("call-1", "memory_create", "{\"name\":\"sidechain.md\",\"content\":\"hello-sidechain\"}"),
                2 => ToolSse("call-2", "memory_read", "{\"name\":\"sidechain.md\"}"),
                3 => TextSse("final answer"),
                _ => TextSse("second answer")
            };
            await LoopbackProviderServer.WriteAsync(stream, body, ct);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");

        var first = await (await runtime.SendAsync("c", "first question", config, token: token))!.Completion.WaitAsync(token);
        Assert.Equal(RunStatus.Completed, first.Status);
        Assert.Null(first.Error);

        var second = await (await runtime.SendAsync("c", "follow up", config, token: token))!.Completion.WaitAsync(token);
        Assert.Equal(RunStatus.Completed, second.Status);
        Assert.Null(second.Error);

        var graph = runtime.Store.ReadSnapshot("c")!;
        var selected = DesktopRuntime.SelectedMessages(graph);
        Assert.Equal(4, selected.Count);
        Assert.All(selected, row => Assert.True(DesktopRuntime.IsVisibleMessage(row)));
        var user1 = selected[0];
        var model1 = selected[1];
        var user2 = selected[2];
        var model2 = selected[3];
        Assert.Equal(user1.Id, model1.ParentId);
        Assert.Equal(model1.Id, user2.ParentId);
        Assert.Equal("final answer", model1.Payload.Element.GetProperty("text").GetString());
        Assert.Equal("second answer", model2.Payload.Element.GetProperty("text").GetString());

        var tools = graph.Messages.Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal))
            .OrderBy(m => m.RunSequence).ToArray();
        var results = graph.Messages.Where(m => m.Id.StartsWith("result_", StringComparison.Ordinal))
            .OrderBy(m => m.RunSequence).ToArray();
        Assert.Equal(2, tools.Length);
        Assert.Equal(2, results.Length);
        Assert.Equal(model1.Id, tools[0].ParentId);
        Assert.Equal(tools[0].Id, results[0].ParentId);
        Assert.Equal(results[0].Id, tools[1].ParentId);
        Assert.Equal(tools[1].Id, results[1].ParentId);
        Assert.All(graph.MessageSelections, edge =>
        {
            Assert.False(edge.ChildId.StartsWith("tool_", StringComparison.Ordinal));
            Assert.False(edge.ChildId.StartsWith("result_", StringComparison.Ordinal));
        });

        Assert.DoesNotContain("toolResult", model1.Payload.Json);
        var display = DesktopRuntime.ResolveDisplayMessage(graph, model1);
        var resolvedTools = display.Payload.Element.GetProperty("segments").EnumerateArray()
            .Where(s => s.GetProperty("type").GetString() == "tool").ToArray();
        Assert.Equal(2, resolvedTools.Length);
        Assert.Equal(tools[0].Id, resolvedTools[0].GetProperty("toolRoundId").GetString());
        Assert.Equal(tools[1].Id, resolvedTools[1].GetProperty("toolRoundId").GetString());
        Assert.Contains("hello-sidechain", resolvedTools[1].GetProperty("toolResult").GetString());

        // Drain the first 3 pass requests and verify turn 2 compiles full multi-round protocol history.
        await server.NextRequestAsync(token);
        await server.NextRequestAsync(token);
        await server.NextRequestAsync(token);
        using var turn2Body = JsonDocument.Parse((await server.NextRequestAsync(token)).Body);
        var roles = turn2Body.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("role").GetString()!).ToArray();
        Assert.Equal(["user", "assistant", "tool", "assistant", "tool", "assistant", "user"], roles);
    }

    [Fact]
    public async Task ForkAndSyncPreserveMultiRoundSideChainWithoutProtocolSelections()
    {
        var token = TestContext.Current.CancellationToken;
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, ct) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, ct);
            var body = Interlocked.Increment(ref pass) switch
            {
                1 => ToolSse("fork-1", "memory_create", "{\"name\":\"fork.md\",\"content\":\"fork-value\"}"),
                2 => ToolSse("fork-2", "memory_read", "{\"name\":\"fork.md\"}"),
                _ => TextSse("multi-round done")
            };
            await LoopbackProviderServer.WriteAsync(stream, body, ct);
        });
        await using var sourceRuntime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var run = await (await sourceRuntime.SendAsync("c", "run tools", config, token: token))!.Completion.WaitAsync(token);
        Assert.Equal(RunStatus.Completed, run.Status);
        var source = sourceRuntime.Store.ReadSnapshot("c")!;
        var sourceToolIds = source.Messages.Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal))
            .Select(m => m.Id).ToHashSet(StringComparer.Ordinal);

        var forkedConversation = await sourceRuntime.ForkConversationAsync("c", token: token);
        var forked = sourceRuntime.Store.ReadSnapshot(forkedConversation.Id)!;
        var forkedSelected = DesktopRuntime.SelectedMessages(forked);
        Assert.Equal(2, forkedSelected.Count);
        var forkedModel = forkedSelected[1];
        var forkedToolIds = forked.Messages.Where(m => m.Id.StartsWith("tool_", StringComparison.Ordinal))
            .Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(2, forkedToolIds.Count);
        Assert.Empty(sourceToolIds.Intersect(forkedToolIds));
        foreach (var resultRow in forked.Messages.Where(m => m.Id.StartsWith("result_", StringComparison.Ordinal)))
        {
            var refRound = resultRow.Payload.Element.GetProperty("segments")[0].GetProperty("toolRoundId").GetString();
            Assert.Equal(resultRow.ParentId, refRound);
            Assert.Contains(refRound!, forkedToolIds);
        }
        var forkedDisplay = DesktopRuntime.ResolveDisplayMessage(forked, forkedModel);
        Assert.Contains("fork-value", forkedDisplay.Payload.Json);

        // Sync to a peer replica and verify protocol rows never pollute selections or split visible turns.
        var pair = new string('a', 64);
        sourceRuntime.Store.ShareSync(pair, "c");
        var exported = Assert.Single(sourceRuntime.Store.ExportSync(pair));
        await using var peerRuntime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.True(peerRuntime.Store.ApplySync(pair, exported));
        var peerId = Assert.Single(peerRuntime.Store.SharedSync(pair)).Key;
        var peerGraph = peerRuntime.Store.ReadSnapshot(peerId)!;
        var peerSelected = DesktopRuntime.SelectedMessages(peerGraph);
        Assert.Equal(2, peerSelected.Count);
        Assert.All(peerSelected, row => Assert.True(DesktopRuntime.IsVisibleMessage(row)));
        Assert.All(peerGraph.MessageSelections, edge =>
        {
            Assert.False(edge.ChildId.StartsWith("tool_", StringComparison.Ordinal));
            Assert.False(edge.ChildId.StartsWith("result_", StringComparison.Ordinal));
        });
        var peerDisplay = DesktopRuntime.ResolveDisplayMessage(peerGraph, peerSelected[1]);
        Assert.Contains("fork-value", peerDisplay.Payload.Json);
    }
}
