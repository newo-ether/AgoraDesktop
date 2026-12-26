using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloModelTests
{
    [Fact]
    public async Task ModelPatchIsAtomicAndUsesTheDesktopControls()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SaveProvider(new("Responses", ProviderProtocol.OpenAiResponses, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["b"]));
        runtime.SetEnabledModels([new("Relay", "a"), new("Responses", "b")]);
        using var session = new FiloSession(runtime);
        async Task<JsonElement> Dispatch(object command) => JsonSerializer.SerializeToElement(
            await session.DispatchAsync(JsonSerializer.SerializeToElement(command), token), JsonSerializerOptions.Web);
        var models = (await Dispatch(new { op = "models" })).GetProperty("models");
        var responses = models.EnumerateArray().Single(m => m.GetProperty("id").GetString() == "Responses:b");
        Assert.Contains(responses.GetProperty("serviceTiers").EnumerateArray(), t => t.GetProperty("id").GetString() == "fast");
        var result = await Dispatch(new { op = "create", model = "Relay:a", clientId = "controls", text = "hello", effort = "none" });
        var id = result.GetProperty("session").GetProperty("id").GetString()!;
        while (runtime.ReadGeneratingConversations().Contains(id)) await Task.Delay(15, token);
        Assert.False(runtime.ReadChatThinking(id).Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Dispatch(new { op = "settings", id, model = "Responses:b", effort = "high", serviceTier = "illegal" }));
        Assert.Equal("Relay:a", runtime.Store.ReadConversationModel(id));
        Assert.False(runtime.ReadChatThinking(id).Enabled);
        await Dispatch(new { op = "settings", id, model = "Responses:b", effort = "high", serviceTier = "fast" });
        Assert.Equal("Responses:b", runtime.Store.ReadConversationModel(id));
        Assert.True(runtime.ReadChatThinking(id).Enabled);
        var state = (await Dispatch(new { op = "page", id })).GetProperty("runtime");
        Assert.Equal("high", state.GetProperty("effort").GetString());
        Assert.True(state.GetProperty("contextTokens").GetInt64() > 0);
        Assert.Equal(runtime.EffectiveContextWindow(id), state.GetProperty("contextWindow").GetInt32());
        Assert.Equal("fast", state.GetProperty("serviceTier").GetString());
        await Dispatch(new { op = "settings", id, serviceTier = (string?)null });
        Assert.False(runtime.ReadChatThinking(id).ServiceTierEnabled);
        Assert.Equal("high", runtime.ReadChatThinking(id).Effort);
    }
}
