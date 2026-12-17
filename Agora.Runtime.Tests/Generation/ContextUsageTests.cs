using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ContextUsageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, "0")]
    [InlineData(64, "64")]
    [InlineData(1000, "1000")]
    [InlineData(1024, "1K")]
    [InlineData(128000, "125K")]
    [InlineData(1048576, "1M")]
    public void LabelsMatchContextBudgetWithoutLegacyMigration(int tokens, string expected) => Assert.Equal(expected, ContextUsage.CompactLabel(tokens));

    [Fact]
    public void ReserveAndThresholdUseTheSameCeilingAndDoNotHideOverflow()
    {
        var usage = new ContextUsage(101, 1, 2, 88, 90, true);
        Assert.True(usage.OverCompactThreshold);
        Assert.Equal(10, usage.Parts.Single(part => part.Key == "reserved").Tokens);
        Assert.Equal(0, usage.Parts.Single(part => part.Key == "free").Tokens);
        var overflow = usage with { MessageTokens = 200 };
        Assert.Equal(1, overflow.Fraction);
        Assert.Equal("201%", overflow.PercentLabel);
        Assert.DoesNotContain((usage with { CompactEnabled = false }).Parts, part => part.Key == "reserved");
        Assert.False((usage with { MessageTokens = 87 }).OverCompactThreshold);
    }

    [Fact]
    public async Task AccountingUsesSelectedPromptToolsAndMessagesWithoutNetworkAndAcrossProtocols()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        foreach (var key in new[] { "todoEnabled", "goalEnabled", "webSearchEnabled", "automationToolsEnabled", "askUserEnabled", "accessSavedMemories", "accessActiveMemory", "accessSkills", "accessPastConversations" })
            runtime.Settings.Update(root => root[key] = false);
        runtime.Settings.Update(root => { root["contextTokenBudget"] = 101; root["contextCompactThresholdPercent"] = 90; root["contextCompactEnabled"] = true;
            root["systemPrompts"] = JsonNode.Parse("[{\"id\":\"p\",\"title\":\"Prompt\",\"content\":\"selected instruction\"}]"); });
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "model");
        var empty = await runtime.EstimateContextAsync("empty", configuration, Token);
        Assert.Equal(0, empty.EstimatedTokens);
        await runtime.SetConversationSystemPromptAsync("c", "p", Token);
        var draft = await runtime.EstimateContextAsync("c", configuration, Token);
        Assert.True(draft.SystemTokens > 0);
        Assert.Equal(0, draft.ToolTokens);
        Assert.Equal(0, draft.MessageTokens);
        await (await runtime.SendAsync("c", "question", configuration, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        var actual = await runtime.EstimateContextAsync("c", configuration, Token);
        Assert.Equal(draft.SystemTokens, actual.SystemTokens);
        Assert.True(actual.MessageTokens > 0);
        foreach (var protocol in Enum.GetValues<Agora.Providers.ProviderProtocol>())
        {
            var other = new OpenAiChatConfiguration(server.Endpoint, "model", protocol: protocol);
            var estimate = await runtime.EstimateContextAsync("c", other, Token);
            Assert.Equal(actual, estimate);
        }
        runtime.Settings.Update(root => root["askUserEnabled"] = true);
        var withTools = await runtime.EstimateContextAsync("c", configuration, Token);
        Assert.True(withTools.ToolTokens > 0);
        Assert.Equal(actual.MessageTokens, withTools.MessageTokens);
        Assert.Equal(actual.SystemTokens, withTools.SystemTokens);
        Assert.Equal(4096, withTools.TokenBudget);
        Assert.Equal(409, withTools.Parts.Single(part => part.Key == "reserved").Tokens);
    }
}
