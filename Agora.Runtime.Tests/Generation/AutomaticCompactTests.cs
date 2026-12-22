using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AutomaticCompactTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggeringInputStaysQueuedUntilExactCompactSuccess(bool failCompact)
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int mode = 0;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            if (mode == 1)
            {
                mode = 2;
                await release.Task.WaitAsync(cancellation);
                if (failCompact)
                {
                    await LoopbackProviderServer.WriteAsync(stream, "data: {\"error\":{\"message\":\"synthetic compact failure\"}}\n\n", cancellation);
                    return;
                }
            }
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        foreach (var input in new[] { "older" + new string('x', 40000), "recent" })
        {
            await (await runtime.SendAsync("c", input, config, token: token))!.Completion.WaitAsync(token);
            await server.NextRequestAsync(token);
        }
        var before = runtime.Store.ReadSnapshot("c")!;
        runtime.Settings.Update(root =>
        {
            root["contextCompactEnabled"] = true;
            root["contextTokenBudget"] = 4096;
            root["contextCompactRetainCount"] = 2;
            root["contextCompactPrompt"] = "  \n\t";
        });
        mode = 1;
        var receipt = await runtime.SendOrQueueAsync("c", "trigger exactly once", config, token);
        Assert.True(receipt.Queued);
        var compactWire = await server.NextRequestAsync(token);
        Assert.DoesNotContain("trigger exactly once", compactWire.Body);
        using var request = System.Text.Json.JsonDocument.Parse(compactWire.Body);
        Assert.Equal(CompactDefaults.Prompt + "\n\n" + CompactDefaults.Control,
            request.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        var inFlight = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages.Count + 1, inFlight.Messages.Count);
        Assert.Equal(before.Conversation.LastUpdated, inFlight.Conversation.LastUpdated);
        Assert.Equal(1, await runtime.Host.OpenConversation("c").PendingGuidanceCountAsync());
        release.TrySetResult();
        if (!failCompact) await server.NextRequestAsync(token);
        while (await runtime.Host.OpenConversation("c").ReadStateAsync() is not RunState.Idle ||
            (!failCompact && await runtime.Host.OpenConversation("c").PendingGuidanceCountAsync() != 0))
            await Task.Delay(10, token);
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(failCompact ? 3 : 4, after.Runs.Count);
        Assert.Equal(failCompact ? 1 : 0, await runtime.Host.OpenConversation("c").PendingGuidanceCountAsync());
        Assert.Equal(failCompact ? 0 : 1, after.Messages.Count(m => m.Payload.Json.Contains("trigger exactly once")));
    }

    [Theory]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("a b", 2)]
    [InlineData("中文🙂", 2)]
    public void OfflineEstimateMatchesComposeO200k(string text, int expected) => Assert.Equal(expected, ContextTokenEstimate.CountText(text));
}
