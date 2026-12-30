using System.Collections.Concurrent;
using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CompactNotificationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactAndReplacementAreSilentAndTheNextReplyIsNot(bool remote)
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var events = new ConcurrentQueue<RunStatus>();
        runtime.Host.ReplyFinished += (id, _, status, _) => { if (id == "c") events.Enqueue(status); };
        using var session = new FiloSession(runtime);
        async Task Finish(ExecutionRun? work, bool silent, int replies)
        {
            Assert.NotNull(work);
            var result = await work.Completion.WaitAsync(token);
            Assert.True(result.Persisted);
            Assert.Equal(RunStatus.Completed, result.Status);
            // The mailbox barrier observes the reply event after completion continuations run.
            await runtime.Host.OpenConversation("c").ReadStateAsync();
            if (!remote)
            {
                Assert.Equal(replies, events.Count);
                Assert.All(events, status => Assert.Equal(RunStatus.Completed, status));
                return;
            }
            foreach (var op in new[] { "statuses", "list" })
            {
                var reply = JsonSerializer.SerializeToElement(await session.DispatchAsync(
                    JsonSerializer.SerializeToElement(new { op, ids = new[] { "c" } }), token), JsonSerializerOptions.Web);
                var row = Assert.Single(reply.GetProperty("statuses").EnumerateArray());
                Assert.Equal(work.Identity.RunId, row.GetProperty("completedTurnId").GetString());
                Assert.Equal(silent, row.TryGetProperty("silentCompletion", out var marker) && marker.GetBoolean());
            }
        }

        await Finish(await runtime.SendAsync("c", "one", config, token: token), false, 1);
        await Finish(await runtime.SendAsync("c", "two", config, token: token), false, 2);
        await Finish(await runtime.CompactAsync("c", config, retainCount: 2, token: token), true, 2);
        var old = Assert.Single(runtime.Store.ReadSnapshot("c")!.Messages,
            row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
        await Finish(await runtime.CompactAsync("c", config, retainCount: 2, expectedReplacement: old, token: token), true, 2);
        await Finish(await runtime.SendAsync("c", "real reply", config, token: token), false, 3);
    }
}
