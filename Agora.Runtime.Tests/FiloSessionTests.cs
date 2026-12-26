using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloSessionTests
{
    [Fact]
    public async Task CreationCannotBeReplayedByAReconnectedWorker()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        var command = JsonSerializer.SerializeToElement(new { op = "create", clientId = "draft", text = "hello", model = "Relay:a" });
        using (var initial = new FiloSession(runtime))
            await initial.DispatchAsync(command, token);
        using var next = new FiloSession(runtime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(command, token));
        var row = Assert.Single(runtime.ReadChatCatalog());
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "send", id = row.Id, clientId = "draft", text = "hello" }), token));
        await next.DispatchAsync(JsonSerializer.SerializeToElement(new { op = "rename", id = row.Id, title = "Renamed" }), token);
        Assert.Equal("Renamed", Assert.Single(runtime.ReadChatCatalog()).Title);
    }

    [Fact]
    public async Task RemoteReadsTheOriginalChatAndCannotStopAReplacementRun()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await release.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.Null(FiloRemoteServer.TryStart(runtime));
        using var session = new FiloSession(runtime);
        var model = new OpenAiChatConfiguration(server.Endpoint, "qwen3.8-max");
        var turn = await runtime.SendRemoteAsync("c", "hello", "client", model, false, token);
        try
        {
            await server.NextRequestAsync(token);
            var page = JsonSerializer.SerializeToElement(await session.DispatchAsync(
                JsonSerializer.SerializeToElement(new { op = "page", id = "c" }), token), JsonSerializerOptions.Web);
            Assert.Equal(turn, page.GetProperty("runtime").GetProperty("activeTurnId").GetString());
            var message = page.GetProperty("messages")[0];
            Assert.Equal("hello", message.GetProperty("text").GetString());
            Assert.Equal("client", message.GetProperty("clientId").GetString());
            Assert.Null(await runtime.Host.OpenConversation("c").StopExpectedAsync("other", token));
            Assert.True(runtime.ReadGeneratingConversations().Contains("c"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(
                JsonSerializer.SerializeToElement(new { op = "page", id = "missing" }), token));
        }
        finally { release.TrySetResult(); }
    }
}
