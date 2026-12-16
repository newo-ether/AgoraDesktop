using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SystemPromptTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    [Fact]
    public async Task ExplicitSelectionPersistsIntoFirstConversationAndProviderRequestAndFork()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        string forkId;
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Settings.Update(root => root["systemPrompts"] = JsonNode.Parse("[{\"id\":\"a\",\"title\":\"Alpha\",\"content\":\"selected instruction\"},{\"id\":\"b\",\"title\":\"Beta\",\"content\":\"global instruction\"}]"));
            runtime.Settings.Update(root => root["activeSystemPromptId"] = "b");
            await runtime.SetConversationSystemPromptAsync("c", "a", Token);
            Assert.Empty(runtime.Store.ReadConversations());
            var config = new OpenAiChatConfiguration(server.Endpoint, "model");
            await (await runtime.SendAsync("c", "question", config, token: Token))!.Completion.WaitAsync(Token);
            Assert.Contains("selected instruction", (await server.NextRequestAsync(Token)).Body);
            Assert.Equal("a", runtime.ReadConversationSystemPromptId("c"));
            var fork = await runtime.ForkConversationAsync("c", token: Token); forkId = fork.Id;
            Assert.Equal("a", runtime.ReadConversationSystemPromptId(forkId));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetConversationSystemPromptAsync("c", "missing", Token));
            Assert.Equal("a", runtime.ReadConversationSystemPromptId("c"));
            await runtime.SetConversationSystemPromptAsync("c", null, Token);
            await (await runtime.SendAsync("c", "next", config, token: Token))!.Completion.WaitAsync(Token);
            Assert.Contains("global instruction", (await server.NextRequestAsync(Token)).Body);
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Null(reopened.ReadConversationSystemPromptId("c"));
        Assert.Equal("a", reopened.ReadConversationSystemPromptId(forkId));
    }
}
