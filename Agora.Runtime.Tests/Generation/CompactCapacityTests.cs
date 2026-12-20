using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CompactCapacityTests
{
    private static readonly DesktopProviderInfo Provider =
        new("TestProvider", ProviderProtocol.OpenAiChat, "https://example.invalid", false, []);

    private sealed class ProviderHandler : HttpMessageHandler
    {
        public string Catalog { get; set; } = """
            {"data":[{"id":"roomy","max_input_tokens":131072},{"id":"tiny","max_input_tokens":64},
                     {"id":"unknown","max_input_tokens":-2},{"id":"shared","context_length":1100}]}
            """;
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(Catalog, Encoding.UTF8, "application/json") };
            var body = await request.Content!.ReadAsStringAsync(token);
            Requests.Add(body);
            using var payload = JsonDocument.Parse(body);
            using var catalog = JsonDocument.Parse(Catalog);
            var model = payload.RootElement.GetProperty("model").GetString();
            var entry = catalog.RootElement.GetProperty("data").EnumerateArray().FirstOrDefault(m => m.GetProperty("id").GetString() == model);
            if (request.RequestUri!.Host == "example.invalid" && entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("max_input_tokens", out var limit) && limit.GetInt32() > 0 &&
                ContextTokenEstimate.CountRequest(payload.RootElement) > limit.GetInt32())
                return new(HttpStatusCode.BadRequest) { Content = new StringContent("Request too long") };
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"reply\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static async Task<OpenAiChatConfiguration> ConfigureAsync(DesktopRuntime runtime, HttpClient client, CancellationToken token)
    {
        runtime.SaveProvider(Provider);
        runtime.SetProviderKey(Provider.Name, "test-key");
        Assert.Null((await runtime.SyncProviderModelsAsync(Provider.Name, client, token)).Error);
        runtime.SetEnabledModels([new(Provider.Name, "roomy"), new(Provider.Name, "tiny"),
            new(Provider.Name, "unknown"), new(Provider.Name, "shared")]);
        return runtime.ReadChatModels("TestProvider:roomy").Configuration!;
    }

    [Fact]
    public async Task ChecksActualCompactTargetBeforeCreatingOrReplacingRowsWithoutTruncatingToSoftBudget()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new ProviderHandler();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var main = await ConfigureAsync(runtime, client, token);
        var tiny = runtime.CompactConfiguration(main, "TestProvider:tiny", false);
        var text = new string('x', 48000);
        await (await runtime.SendAsync("c", text, main, token: token))!.Completion.WaitAsync(token);
        await runtime.SetGenerationParametersAsync("c", new GenerationParameters(ContextWindow: 4096), token);
        var error = await Assert.ThrowsAsync<CompactCapacityException>(() =>
            runtime.CompactAsync("c", tiny, preserveSystemPrompt: false, token: token));
        Assert.Equal(64, error.Capacity);
        Assert.True(error.Estimate > 4096);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(runtime.Store.ReadSnapshot("c")!.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));

        var automatic = await runtime.CompactAsync("c", main, automatic: true, token: token);
        Assert.Equal(RunStatus.Completed, (await automatic!.Completion.WaitAsync(token)).Status);
        Assert.Contains(text, handler.Requests.Last());
        var capsule = Assert.Single(runtime.Store.ReadSnapshot("c")!.Messages, m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        await Assert.ThrowsAsync<CompactCapacityException>(() =>
            runtime.CompactAsync("c", tiny, preserveSystemPrompt: false, token: token, replaceMessageId: capsule.Id));
        Assert.Equal(capsule, runtime.Store.ReadSnapshot("c")!.Messages.Single(m => m.Id == capsule.Id));
        Assert.Equal(2, handler.Requests.Count);

        var unknown = runtime.CompactConfiguration(main, "TestProvider:unknown", false);
        var retry = await runtime.CompactAsync("c", unknown, preserveSystemPrompt: false, token: token, replaceMessageId: capsule.Id);
        Assert.Equal(RunStatus.Completed, (await retry!.Completion.WaitAsync(token)).Status);
        Assert.Contains(text, handler.Requests.Last());
    }

    [Fact]
    public async Task ReservesRequestedOutputAndIgnoresStaleCatalogAfterEndpointChange()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new ProviderHandler();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var main = await ConfigureAsync(runtime, client, token);
        await (await runtime.SendAsync("c", "short", main, token: token))!.Completion.WaitAsync(token);
        await runtime.SetGenerationParametersAsync("c", new GenerationParameters(MaxTokens: 1024), token);
        var compact = runtime.CompactConfiguration(main, "TestProvider:shared", false);
        var error = await Assert.ThrowsAsync<CompactCapacityException>(() =>
            runtime.CompactAsync("c", compact, compactPrompt: new string('x', 900), preserveSystemPrompt: false, token: token));
        Assert.Equal(76, error.Capacity);
        runtime.SaveProvider(Provider with { BaseUrl = "https://other.invalid" });
        var updated = runtime.ReadChatModels("TestProvider:tiny").Configuration!;
        Assert.Equal("other.invalid", updated.Endpoint.Host);
        var run = await runtime.CompactAsync("c", updated, preserveSystemPrompt: false, token: token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(token)).Status);
    }

    [Fact]
    public async Task RawModelReferencesKeepTheirProviderAcrossSelectionChangesAndRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new ProviderHandler();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        var main = await ConfigureAsync(runtime, client, token);
        await (await runtime.SendAsync("c", new string('y', 2048), main, token: token))!.Completion.WaitAsync(token);
        runtime.SelectProviderModel(new(Provider.Name, "tiny"));
        var original = runtime.ActiveConfiguration!;
        var other = Provider with { Name = "Other" };
        runtime.SaveProvider(other);
        runtime.SetProviderKey(other.Name, "another");
        handler.Catalog = """{"data":[{"id":"tiny","max_input_tokens":131072}]}""";
        Assert.Null((await runtime.SyncProviderModelsAsync(other.Name, client, token)).Error);
        runtime.SetEnabledModels([new(Provider.Name, "tiny"), new(other.Name, "tiny")]);
        runtime.SelectProviderModel(new(other.Name, "tiny"));
        Assert.Equal(original.Model, runtime.ActiveConfiguration!.Model);
        await Assert.ThrowsAsync<CompactCapacityException>(() =>
            runtime.CompactAsync("c", original, preserveSystemPrompt: false, token: token));
        handler.Catalog = """{"data":[{"id":"tiny"}]}""";
        Assert.Null((await runtime.SyncProviderModelsAsync(Provider.Name, client, token)).Error);
        var run = await runtime.CompactAsync("c", original, preserveSystemPrompt: false, token: token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(token)).Status);
    }

    [Fact]
    public async Task AssociatesGeminiInputLimitWithNormalizedModelId()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new ProviderHandler { Catalog = """{"models":[{"name":"models/flash","inputTokenLimit":8192}]}""" };
        using var client = new HttpClient(handler);
        var result = await DesktopModelSync.FetchAsync(Provider with { Protocol = ProviderProtocol.Gemini },
            "test-key", http: client, cancellationToken: token);
        Assert.Equal(8192, result.Capacities!["flash"].Input);
    }
}
