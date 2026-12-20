using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SyncedContextTests
{
    private const string Output = "工具返回值，保留原文";
    private static readonly Uri Endpoint = new("http://127.0.0.1:1/chat");

    [Fact]
    public async Task ImportedInlineRoundPreservesQuestionAndOnlySelectedBranch()
    {
        using var store = new SqliteConversationStore(SqliteConversationTreeTests.PrivatePath());
        var pair = new string('a', 64);
        Assert.True(store.ApplySync(pair, SqliteConversationTreeTests.Tree()));
        var graph = store.ReadSnapshot(Assert.Single(store.SharedSync(pair)).Key)!;
        var answer = graph.Messages.Single(m => m.RunSequence == 3);
        var request = await OpenAiChatContext.CompileAsync(graph, answer.Id, new(Endpoint, "model"),
            TestContext.Current.CancellationToken);
        var messages = request.Payload.GetProperty("messages");
        Assert.Contains("Generate", messages[0].GetRawText());
        Assert.Equal("call1", messages[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("Image", messages[2].GetProperty("content").GetString());
        Assert.Contains("Done", messages.GetRawText());
        Assert.DoesNotContain("Other branch", messages.GetRawText());
    }

    [Fact]
    public async Task OutOfOrderResultsStayInCallOrderWithAccurateSourceIds()
    {
        var graph = Graph("parallel");
        var sources = new Dictionary<System.Text.Json.Nodes.JsonNode, HashSet<string>>();
        var messages = await OpenAiChatContext.CompileMessagesAsync(graph, "next", new(Endpoint, "model"),
            TestContext.Current.CancellationToken, sources: sources);
        Assert.Equal("second", messages[2]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("second result", messages[2]!["content"]!.GetValue<string>());
        Assert.Equal("result_second", Assert.Single(sources[messages[2]!]));
        Assert.Equal("call", messages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("result_call", Assert.Single(sources[messages[3]!]));
    }

    [Fact]
    public async Task CommittedHistoryMatchesNativeRequestAndIdleEstimate()
    {
        var config = new OpenAiChatConfiguration(Endpoint, "model");
        var graph = Graph();
        var ct = TestContext.Current.CancellationToken;
        var local = await OpenAiChatContext.CompileMessagesAsync(Graph(synced: false), "next", config, ct);
        var synced = await OpenAiChatContext.CompileMessagesAsync(graph, "next", config, ct);
        var idle = await OpenAiChatContext.CompileMessagesAsync(graph, "next", config, ct, accountPendingTools: true);
        Assert.Equal(local.ToJsonString(), synced.ToJsonString());
        Assert.Equal(synced.ToJsonString(), idle.ToJsonString());
        var request = await OpenAiChatContext.CompileAsync(graph, "next", config, ct);
        var messages = request.Payload.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "tool", "assistant", "user" },
            messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(Output, messages[2].GetProperty("content").GetString());
        Assert.Equal("call", messages[2].GetProperty("tool_call_id").GetString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("wrong-id")]
    [InlineData("invalid-id")]
    [InlineData("invalid-name")]
    [InlineData("invalid-args")]
    [InlineData("duplicate-args")]
    [InlineData("duplicate-call")]
    [InlineData("stopped-segment")]
    [InlineData("hosted")]
    [InlineData("stopped")]
    [InlineData("unsigned")]
    public async Task IncompatibleOrIncompleteHistoryKeepsOneReadableResult(string problem)
    {
        var config = problem == "unsigned"
            ? new OpenAiChatConfiguration(Endpoint, "gemini-3", protocol: ProviderProtocol.Gemini)
            : new OpenAiChatConfiguration(Endpoint, "model");
        var messages = await OpenAiChatContext.CompileMessagesAsync(Graph(problem), "next", config,
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain(messages, m => m!["tool_calls"] != null || m["role"]!.GetValue<string>() == "tool");
        var text = string.Join("\n", messages.Select(m => m!["content"]!.GetValue<string>()));
        Assert.Contains("[Archived tool", text);
        Assert.Equal(1, text.Split(Output).Length - 1);
        Assert.DoesNotContain("\\u5DE5", text, StringComparison.OrdinalIgnoreCase);
    }

    private static DurableGraphSnapshot Graph(string problem = "", bool synced = true)
    {
        var id = problem == "invalid-id" ? "bad id" : "call";
        var name = problem == "invalid-name" ? "bad name" : "read";
        var args = problem switch
        {
            "invalid-args" => "[]",
            "duplicate-args" => """{"a":0,"a":1}""",
            _ => """{"path":"测试.txt"}"""
        };
        object Segment(string key, string output = Output) => new
        {
            type = problem == "hosted" ? "hosted_tool" : "tool", toolCallId = key, toolName = name, toolArgs = args,
            toolResult = output, toolResultText = output, toolState = problem == "stopped-segment" ? "stopped" : "succeeded"
        };
        StoredMessage Row(string key, string? parent, StoredMessageRole role, string text, object[] segments,
            StoredMessageStatus status = StoredMessageStatus.Success) =>
            new(key, "c", parent, "r", 0, role, status, 1,
                payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text, syncHistory = synced, segments })));
        var rows = new List<StoredMessage>
        {
            Row("u", null, StoredMessageRole.User, "question", []),
            Row("m", "u", StoredMessageRole.Model, "answer",
                [new { type = "tool", toolCallId = id, toolRoundId = "tool_round" }]),
            Row("tool_round", "m", StoredMessageRole.Model, "", problem switch
                {
                    "parallel" => [Segment("second", "second result"), Segment(id)],
                    "duplicate-call" => [Segment(id), Segment(id)],
                    _ => [Segment(id)]
                },
                problem == "stopped" ? StoredMessageStatus.Stopped : StoredMessageStatus.Success),
            Row("next", "m", StoredMessageRole.User, "next", [])
        };
        if (problem != "missing")
            rows.Add(Row("result_call", "tool_round", StoredMessageRole.User, Output,
                [Segment(problem == "wrong-id" ? "other" : id)]));
        if (problem == "duplicate")
            rows.Add(Row("result_extra", "tool_round", StoredMessageRole.User, Output, [Segment(id)]));
        if (problem is "parallel" or "duplicate-call")
            rows.Add(Row("result_second", "tool_round", StoredMessageRole.User, "second result",
                [Segment("second", "second result")]));
        return new(new StoredConversation("c", "test", "model", 1, 1), [], rows, [], []);
    }
}
