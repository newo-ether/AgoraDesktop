using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopProviderCatalogTests
{
    private const string Id = "custom-provider-11111111-1111-4111-8111-111111111111";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void ReadingMissingCatalogHasNoSettingsOrNetworkEffects()
    {
        var paths = DesktopRuntimeTests.Paths();
        var settings = new DesktopSettingsStore(paths);
        Assert.Empty(DesktopProviderCatalog.Read(Object(settings.Read().Json)));
        Assert.False(Directory.Exists(paths.Root));
    }

    [Theory]
    [InlineData("openai", false, ProviderProtocol.OpenAiChat, "/v1/chat/completions")]
    [InlineData("openai", true, ProviderProtocol.OpenAiResponses, "/v1/responses")]
    [InlineData("anthropic", false, ProviderProtocol.Anthropic, "/v1/messages")]
    [InlineData("google", false, ProviderProtocol.Gemini, "/v1/models/model:streamGenerateContent")]
    public void CustomIdentityAndProtocolAreResolvedWithoutChangingPortableData(string protocol, bool responses, ProviderProtocol expected, string path)
    {
        var portable = Object("""
            {"enabledModels":["Old:Name:model"],"customModels":["Old:Name:model"],
             "customProviders":[{"id":"ID","name":"Renamed","legacyNames":["Old","Old:Name"],"protocol":"PROTOCOL","responsesApiEnabled":RESPONSES}],
             "providerBaseUrls":{"Renamed":"http://127.0.0.1:12345/v1/"}}
            """.Replace("ID", Id, StringComparison.Ordinal).Replace("PROTOCOL", protocol, StringComparison.Ordinal)
                .Replace("RESPONSES", responses ? "true" : "false", StringComparison.Ordinal));
        string before = portable.ToJsonString();
        var preset = Assert.Single(DesktopProviderCatalog.Read(portable));
        Assert.Equal(Id + ":model", preset.ModelId); Assert.Equal("model", preset.ApiModel);
        Assert.Equal(expected, preset.Protocol); Assert.Equal(path, preset.Endpoint!.AbsolutePath);
        Assert.Null(preset.UnavailableReason); Assert.Equal(before, portable.ToJsonString());
        var configuration = preset.CreateConfiguration("synthetic");
        Assert.Equal(preset.ModelId, configuration.Model); Assert.Equal("model", configuration.ApiModel);
        Assert.Equal("model", configuration.WithOptions(configuration.Options, responses).ApiModel);
        Assert.Equal("model", configuration.WithSystemPrompt(_ => ValueTask.FromResult<string?>("test")).ApiModel);
        Assert.Equal("model", configuration.WithMediaRoot(Path.GetTempPath()).ApiModel);
        Assert.Equal("model", configuration.WithConnection(configuration.Endpoint, configuration.Model, null, configuration.ResolveSystemPromptAsync).ApiModel);
        Assert.Equal("other", configuration.WithConnection(configuration.Endpoint, "other", null, configuration.ResolveSystemPromptAsync).ApiModel);
    }

    [Theory]
    [InlineData("Local:model", "Local model")]
    [InlineData("Unknown:model", "no supported")]
    [InlineData("unprefixed", "no supported")]
    [InlineData("OpenAI:", "empty")]
    public void UnavailableModelsRemainVisibleAndFailClosed(string model, string reason)
    {
        var preset = Assert.Single(DesktopProviderCatalog.Read(new JsonObject { ["selectedModel"] = model }));
        Assert.Contains(reason, preset.UnavailableReason); Assert.Null(preset.Endpoint);
        Assert.Throws<InvalidOperationException>(() => preset.CreateConfiguration());
    }

    [Theory]
    [InlineData("file:///C:/test")]
    [InlineData("https://user:password@host.invalid/v1")]
    [InlineData("https://host.invalid/v1?key=secret")]
    [InlineData("https://host.invalid/v1#fragment")]
    public void UnsafeBaseUrlsNeverBecomeConnectionSuggestions(string url)
    {
        var portable = new JsonObject { ["selectedModel"] = "OpenAI:model", ["providerBaseUrls"] = new JsonObject { ["OpenAI"] = url } };
        var preset = Assert.Single(DesktopProviderCatalog.Read(portable));
        Assert.Null(preset.Endpoint); Assert.NotNull(preset.UnavailableReason);
    }

    [Fact]
    public void AnthropicCacheDefaultsAndExplicitOffFollowImportedOwner()
    {
        var portable = Object("{\"selectedModel\":\"Anthropic:claude\"}");
        var preset = Assert.Single(DesktopProviderCatalog.Read(portable));
        Assert.Equal("1h", preset.Options.Element.GetProperty("cache_control").GetProperty("ttl").GetString());
        portable["anthropicCacheEnabled"] = false;
        Assert.False(Assert.Single(DesktopProviderCatalog.Read(portable)).Options.Element.TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task SendAndContinuationKeepDurableIdentityButDispatchApiModel()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string identity = Id + ":model";
        var configuration = new OpenAiChatConfiguration(server.Endpoint, identity, apiModel: "model");
        var first = await runtime.SendAsync("c", "question", configuration, token: Token);
        Assert.True((await first!.Completion.WaitAsync(Token)).Persisted);
        var second = await runtime.SendAsync("c", "next", configuration, token: Token);
        Assert.True((await second!.Completion.WaitAsync(Token)).Persisted);
        for (int i = 0; i < 2; i++)
        {
            var request = await server.NextRequestAsync(Token);
            Assert.Equal("model", JsonDocument.Parse(request.Body).RootElement.GetProperty("model").GetString());
        }
        var graph = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(identity, graph.Conversation.ModelId);
        Assert.All(graph.Messages.Where(message => message.Role == StoredMessageRole.Model), message => Assert.Equal(identity, message.ModelName));
    }
}
