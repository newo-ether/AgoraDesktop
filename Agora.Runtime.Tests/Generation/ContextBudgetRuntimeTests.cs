using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ContextBudgetRuntimeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmallBudgetDropsOnlyOldPrefixWhileCanonicalUsageRemainsComplete(bool byModel)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model", systemPrompt: _ => ValueTask.FromResult<string?>("fixed instruction"))
            { CatalogProvider = "Relay" };
        string old = "old-prefix:" + new string('x', 40000);
        await (await runtime.SendAsync("c", old, config, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        if (byModel) runtime.SetModelAlias(new("Relay", "model"), null, context: new(4096));
        else await runtime.SetGenerationParametersAsync("c", new(4096), Token);
        var usage = await runtime.EstimateContextAsync("c", config, Token);
        Assert.True(usage.MessageTokens > 4096); Assert.Equal(4096, usage.TokenBudget);
        await (await runtime.SendAsync("c", "latest-user", config, token: Token))!.Completion.WaitAsync(Token);
        using var request = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("fixed instruction", messages[0].GetProperty("content").GetString());
        Assert.Equal("latest-user", messages[1].GetProperty("content").GetString());
        Assert.DoesNotContain("old-prefix", request.RootElement.GetRawText());
        Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Payload.Json.Contains("old-prefix"));
        Assert.True((await runtime.EstimateContextAsync("c", config, Token)).MessageTokens > 4096);
    }

    [Fact]
    public async Task OversizedNewestUserAndItsCompleteToolRoundSurviveSoftBudget()
    {
        int count = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            string data = Interlocked.Increment(ref count) == 2
                ? "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"memory_list\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"
                : "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            await LoopbackProviderServer.WriteAsync(stream, data, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(settings => settings["contextCompactEnabled"] = false); // Exercise the soft trim path in isolation.
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        await (await runtime.SendAsync("c", "discard-old:" + new string('x', 16000), config, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        await runtime.SetGenerationParametersAsync("c", new(4096), Token);
        string latest = "latest:" + new string('y', 20000);
        var run = await runtime.SendAsync("c", latest, config, token: Token);
        Assert.Null((await run!.Completion.WaitAsync(Token)).Error);
        await server.NextRequestAsync(Token);
        using var request = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "tool" }, messages.EnumerateArray().Select(row => row.GetProperty("role").GetString()));
        Assert.Equal(latest, messages[0].GetProperty("content").GetString());
        Assert.Equal("call", messages[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("call", messages[2].GetProperty("tool_call_id").GetString());
        Assert.DoesNotContain("discard-old", request.RootElement.GetRawText());
        var graph = runtime.Store.ReadSnapshot("c")!;
        var retained = await runtime.RetainedContextMessageIdsAsync("c", config, Token);
        Assert.All(graph.Messages.Where(row => row.RunId == run.Identity.RunId), row => Assert.Contains(row.Id, retained));
        Assert.All(graph.Messages.Where(row => row.RunId != run.Identity.RunId), row => Assert.DoesNotContain(row.Id, retained));
        Assert.All(graph.Messages, row => Assert.DoesNotContain(row.Id, messages.GetRawText(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParametersCannotChangeDuringAnOwnedRun()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n", token);
            started.SetResult();
            await LoopbackProviderServer.WaitForDisconnectAsync(stream, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var run = await runtime.SendAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"), token: Token);
        await server.NextRequestAsync(Token); await started.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetGenerationParametersAsync("c", new(8192), Token));
        Assert.Equal(new GenerationParameters(), runtime.ReadGenerationParameters("c"));
        await runtime.Host.OpenConversation("c").StopAsync(Token);
        await run!.Completion.WaitAsync(Token);
    }
}
