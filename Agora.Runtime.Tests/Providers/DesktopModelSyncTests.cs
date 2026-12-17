using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopModelSyncTests
{
    private static DesktopDataPaths Paths() => DesktopRuntimeTests.Paths();

    private static string Authority(LoopbackProviderServer server) =>
        server.Endpoint.GetLeftPart(UriPartial.Authority);

    private static Func<System.Net.Sockets.NetworkStream, CancellationToken, Task> RespondJson(string body, int status = 200) =>
        async (stream, cancellationToken) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellationToken, status, "application/json");
            await LoopbackProviderServer.WriteAsync(stream, body, cancellationToken);
        };

    private static DesktopProviderInfo Provider(string baseUrl, ProviderProtocol protocol = ProviderProtocol.OpenAiChat) =>
        new("TestProvider", protocol, baseUrl, false, []);

    [Fact]
    public async Task OpenAiFetchReadsDataIdsAndSendsBearerKey()
    {
        await using var server = new LoopbackProviderServer(RespondJson("""{"data":[{"id":"gpt-5"},{"id":"gpt-4o"}]}"""));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server)), "secret", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["gpt-5", "gpt-4o"], outcome.Models);
        Assert.Null(outcome.Error);
        var captured = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Bearer secret", captured.Headers["Authorization"]);
        Assert.Equal("/models", captured.Target);
    }

    [Fact]
    public async Task AnthropicFetchSendsKeyHeaders()
    {
        await using var server = new LoopbackProviderServer(RespondJson("""{"data":[{"id":"claude-x"}]}"""));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server), ProviderProtocol.Anthropic), "ak", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["claude-x"], outcome.Models);
        var captured = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ak", captured.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", captured.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task AnthropicFetchWithoutKeyFailsClosed()
    {
        var outcome = await DesktopModelSync.FetchAsync(Provider("https://api.anthropic.com/v1", ProviderProtocol.Anthropic), "", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(outcome.Models);
        Assert.Equal("Add an API key to fetch models.", outcome.Error);
    }

    [Fact]
    public async Task GeminiFetchStripsModelsPrefixAndPassesKey()
    {
        await using var server = new LoopbackProviderServer(RespondJson("""{"models":[{"name":"models/gemini-2.5"},{"name":"models/gemini-2.5-flash"}]}"""));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server), ProviderProtocol.Gemini), "abc", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["gemini-2.5", "gemini-2.5-flash"], outcome.Models);
        var captured = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Contains("key=abc", captured.Target);
    }

    [Fact]
    public async Task OllamaFetchReadsTags()
    {
        await using var server = new LoopbackProviderServer(RespondJson("""{"models":[{"name":"llama3:8b"}]}"""));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server), ProviderProtocol.Ollama), null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["llama3:8b"], outcome.Models);
        var captured = await server.NextRequestAsync(TestContext.Current.CancellationToken);
        Assert.Equal("/api/tags", captured.Target);
    }

    [Fact]
    public async Task HttpErrorBecomesFailure()
    {
        await using var server = new LoopbackProviderServer(RespondJson("""{"error":"nope"}""", 401));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server)), "k", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(outcome.Models);
        Assert.Contains("401", outcome.Error);
    }

    [Fact]
    public async Task UnreadableBodyBecomesFailure()
    {
        await using var server = new LoopbackProviderServer(RespondJson("<html>nope</html>"));
        var outcome = await DesktopModelSync.FetchAsync(Provider(Authority(server)), null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(outcome.Models);
        Assert.NotNull(outcome.Error);
    }

    [Fact]
    public async Task EnabledModelsPersistAndPruneWithProviderEdits()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveProvider(new("MyProvider", ProviderProtocol.OpenAiChat, "https://my.example/v1", false, []));
            runtime.SetEnabledModels([new("OpenAI", "gpt-4o"), new("MyProvider", "alpha")]);
            runtime.SetProviderModels("OpenAI", ["gpt-5"]);
            Assert.Equal([new DesktopModelReference("MyProvider", "alpha")], runtime.ReadEnabledModels());
            runtime.RenameProvider("MyProvider", "Renamed");
            Assert.Equal([new DesktopModelReference("Renamed", "alpha")], runtime.ReadEnabledModels());
            runtime.DeleteProvider("Renamed");
            Assert.Empty(runtime.ReadEnabledModels());
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Empty(reopened.ReadEnabledModels());
    }

    [Fact]
    public async Task FetchedModelsPersistPerProvider()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SetFetchedModels("OpenAI", ["gpt-5", "gpt-4o"]);
            runtime.SetFetchedModels("Ollama", []);
        }
        await using var reopened = new DesktopRuntime(paths);
        var fetched = reopened.ReadFetchedModels();
        Assert.Equal(["gpt-5", "gpt-4o"], fetched["OpenAI"]);
        Assert.False(fetched.ContainsKey("Ollama"));
    }

    [Fact]
    public void ModelReferenceRoundTripsTheWireFormat()
    {
        Assert.True(DesktopModelReference.TryParse("OpenAI:gpt-4o:mini", out var reference));
        Assert.Equal("OpenAI", reference!.Provider);
        Assert.Equal("gpt-4o:mini", reference.Model);
        Assert.Equal("OpenAI:gpt-4o:mini", reference.Prefixed);
        Assert.False(DesktopModelReference.TryParse("gpt-4o", out _));
        Assert.False(DesktopModelReference.TryParse(":gpt-4o", out _));
    }
}