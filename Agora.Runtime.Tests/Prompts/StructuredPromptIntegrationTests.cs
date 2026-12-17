using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class StructuredPromptIntegrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonObject Item(string type, string value) => new() { ["type"] = type, ["value"] = value };
    private static JsonObject Prompt() => new()
    {
        ["id"] = "structured", ["title"] = "Structured", ["content"] = "ignored legacy",
        ["systemItems"] = new JsonArray(Item("CUSTOM", "literal {date}|"), Item("PREDEFINED", "active_memory"),
            Item("CUSTOM", "|"), Item("PREDEFINED", "current_model_id")),
        ["userItems"] = new JsonArray(Item("CUSTOM", "U["), Item("PREDEFINED", "sent_date"), Item("CUSTOM", "|"),
            Item("PREDEFINED", "message_model_id"), Item("CUSTOM", "]"), Item("PREDEFINED", "prompt"), Item("CUSTOM", "[/U]")),
        ["assistantItems"] = new JsonArray(Item("CUSTOM", "A["), Item("PREDEFINED", "message_model_id"), Item("CUSTOM", "]"),
            Item("PREDEFINED", "prompt"), Item("CUSTOM", "[/A]"))
    };

    [Fact]
    public async Task RealRequestsWrapHistoryWithoutMutatingDurableBodiesAndAccountingUsesSameProjection()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => { root["systemPrompts"] = new JsonArray(Prompt()); root["activeSystemPromptId"] = "structured"; });
        runtime.ActiveMemory.Create("active_memory", "memory {current_model_id}");
        var config = new OpenAiChatConfiguration(server.Endpoint, "current");
        var run = await runtime.SendAsync("c", "question", config, token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("literal {date}|memory {current_model_id}|current", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        var graph = runtime.Store.ReadSnapshot("c")!;
        var user = graph.Messages.Single(message => message.Role == StoredMessageRole.User);
        var stamp = DateTimeOffset.FromUnixTimeMilliseconds(user.Timestamp).LocalDateTime.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture);
        var userModel = PromptTemplate.ModelName(user.ModelName ?? "");
        Assert.Equal("U[" + stamp + "|" + userModel + "]question[/U]", first.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal("question", user.Payload.Element.GetProperty("text").GetString());
        var wrapped = await runtime.EstimateContextAsync("c", config, Token);
        runtime.Settings.Update(root =>
        {
            var entry = root["systemPrompts"]![0]!;
            entry["userItems"] = new JsonArray(); entry["assistantItems"] = new JsonArray();
        });
        var plain = await runtime.EstimateContextAsync("c", config, Token);
        Assert.True(wrapped.MessageTokens > plain.MessageTokens);
        runtime.Settings.Update(root => root["systemPrompts"] = new JsonArray(Prompt()));
        runtime.ActiveMemory.Edit("active_memory", "replace", content: "updated");
        var next = await runtime.SendAsync("c", "next", config, token: Token);
        Assert.Equal(RunStatus.Completed, (await next!.Completion.WaitAsync(Token)).Status);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        var messages = second.RootElement.GetProperty("messages");
        Assert.Equal("literal {date}|updated|current", messages[0].GetProperty("content").GetString());
        Assert.Equal("A[current]answer[/A]", messages[2].GetProperty("content").GetString());
        Assert.Equal("answer", runtime.Store.ReadSnapshot("c")!.Messages.First(message => message.Role == StoredMessageRole.Model).Payload.Element.GetProperty("text").GetString());
    }

    [Fact]
    public async Task StructuredVariablesRefreshOnTransportRetryWithinSameRun()
    {
        DesktopRuntime? owner = null;
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            if (Interlocked.Increment(ref pass) == 1)
            {
                owner!.ActiveMemory.Edit("active_memory", "replace", content: "after retry");
                await LoopbackProviderServer.WriteAsync(stream, "data: malformed\n\n", token);
            }
            else await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths()); owner = runtime;
        runtime.ActiveMemory.Create("active_memory", "before retry");
        runtime.Settings.Update(root => { root["systemPrompts"] = new JsonArray(Prompt()); root["activeSystemPromptId"] = "structured"; });
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"), token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("literal {date}|before retry|model", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("literal {date}|after retry|model", second.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Single(runtime.Store.ReadSnapshot("c")!.Runs);
    }

    [Fact]
    public async Task DedicatedCompactDoesNotWrapItsInvocationOrInjectOrdinarySystemText()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => { root["systemPrompts"] = new JsonArray(Prompt()); root["activeSystemPromptId"] = "structured"; });
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "question", config, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        var compact = await runtime.CompactAsync("c", config, retainCount: 0, preserveSystemPrompt: false, token: Token);
        Assert.Equal(RunStatus.Completed, (await compact!.Completion.WaitAsync(Token)).Status);
        using var request = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.DoesNotContain("literal {date}", request.RootElement.GetRawText());
        Assert.DoesNotContain("U[", request.RootElement.GetRawText());
        Assert.DoesNotContain("A[", request.RootElement.GetRawText());
        Assert.Equal("Produce the requested context summary now.", request.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
    }

    [Fact]
    public async Task StructuredSkillVariableLateBindsAcrossActualToolContinuationAndToolRowsAreNotWrapped()
    {
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var response = Interlocked.Increment(ref pass) == 1
                ? "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"new_skill\",\"function\":{\"name\":\"skill_create\",\"arguments\":\"{\\\"name\\\":\\\"new\\\",\\\"content\\\":\\\"body\\\",\\\"description\\\":\\\"fresh catalog\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"
                : "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            await LoopbackProviderServer.WriteAsync(stream, response, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["accessSkills"] = true);
        var entry = Prompt();
        entry["systemItems"] = new JsonArray(Item("CUSTOM", "skills:"), Item("PREDEFINED", "skill_catalog"));
        runtime.Settings.Update(root => { root["systemPrompts"] = new JsonArray(entry); root["activeSystemPromptId"] = "structured"; });
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"), token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("skills:", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Contains("<available_skills>\nUse the skill file tools to read a relevant skill before following it. " +
            "Only names and descriptions are preloaded.\n- new.md: fresh catalog\n</available_skills>", second.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        var messages = second.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("", messages.Single(message => message.TryGetProperty("tool_calls", out _)).GetProperty("content").GetString());
        Assert.DoesNotContain("U[", messages.Single(message => message.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!);
        runtime.Settings.Update(root => root["accessSkills"] = false);
        var next = await runtime.SendAsync("c", "next", new OpenAiChatConfiguration(server.Endpoint, "model"), token: Token);
        await next!.Completion.WaitAsync(Token);
        using var disabled = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("skills:", disabled.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }
}
