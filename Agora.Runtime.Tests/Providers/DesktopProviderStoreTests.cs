using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopProviderStoreTests
{
    private static DesktopDataPaths Paths() => DesktopRuntimeTests.Paths();

    [Fact]
    public async Task FreshReadSeedsTheBuiltInsWithoutPersistingThem()
    {
        var paths = Paths();
        await using var runtime = new DesktopRuntime(paths);
        var providers = runtime.ReadProviders();
        Assert.Equal(
            ["Google", "OpenAI", "ChatGPT Account", "Anthropic", "DeepSeek", "DeepSeek Account", "OpenCode Account", "Qwen", "Groq", "Ollama", "Open Router", "OpenCode Go"],
            providers.Select(provider => provider.Name).ToArray());
        Assert.All(providers, provider => Assert.True(provider.BuiltIn));
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("providers", out _));
    }

    [Fact]
    public async Task SavingACustomProviderPersistsAndReopens()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
            runtime.SaveProvider(new("MyRouter", ProviderProtocol.OpenAiChat, "https://router.example/v1", false, []));
        await using var reopened = new DesktopRuntime(paths);
        var provider = reopened.GetProvider("MyRouter");
        Assert.NotNull(provider);
        Assert.Equal("https://router.example/v1", provider!.BaseUrl);
        Assert.False(provider.BuiltIn);
        Assert.Contains(reopened.ReadProviders(), existing => existing.Name == "MyRouter");
    }

    [Fact]
    public async Task SavingAnExistingNameReplacesTheEntry()
    {
        var paths = Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.SaveProvider(new("MyRouter", ProviderProtocol.OpenAiChat, "https://a.example/v1", false, []));
        runtime.SaveProvider(new("MyRouter", ProviderProtocol.Anthropic, "https://b.example/v1", false, []));
        var provider = runtime.GetProvider("MyRouter")!;
        Assert.Equal(ProviderProtocol.Anthropic, provider.Protocol);
        Assert.Equal("https://b.example/v1", provider.BaseUrl);
        Assert.Single(runtime.ReadProviders(), existing => existing.Name == "MyRouter");
    }

    [Fact]
    public async Task DeletingAProviderRemovesItAndPersists()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.DeleteProvider("OpenAI");
            runtime.SaveProvider(new("MyRouter", ProviderProtocol.OpenAiChat, "https://router.example/v1", false, []));
            runtime.DeleteProvider("MyRouter");
        }
        await using var reopened = new DesktopRuntime(paths);
        var names = reopened.ReadProviders().Select(provider => provider.Name).ToArray();
        Assert.DoesNotContain("OpenAI", names);
        Assert.DoesNotContain("MyRouter", names);
        Assert.Contains("Google", names);
    }

    [Fact]
    public async Task ReorderPersistsTheNewOrder()
    {
        var paths = Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.ReorderProviders(["Ollama", "Google", "OpenAI", "Anthropic", "DeepSeek", "Qwen", "Groq", "Open Router", "OpenCode Go"]);
        Assert.Equal("Ollama", runtime.ReadProviders()[0].Name);
        Assert.Equal("Google", runtime.ReadProviders()[1].Name);
    }

    [Fact]
    public async Task RenameCarriesTheNameAcrossReload()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveProvider(new("OldName", ProviderProtocol.OpenAiChat, "https://old.example/v1", false, []));
            runtime.RenameProvider("OldName", "NewName");
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Null(reopened.GetProvider("OldName"));
        Assert.Equal("https://old.example/v1", reopened.GetProvider("NewName")?.BaseUrl);
    }

    [Fact]
    public async Task ModelsPersistPerProvider()
    {
        var paths = Paths();
        await using (var runtime = new DesktopRuntime(paths))
            runtime.SetProviderModels("OpenAI", ["gpt-4o", "gpt-4o-mini"]);
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(["gpt-4o", "gpt-4o-mini"], reopened.GetProvider("OpenAI")!.Models);
    }

    [Fact]
    public async Task SeedingCarriesCustomProvidersFromAStoredImport()
    {
        var paths = Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root =>
        {
            root["customProviders"] = new JsonArray(new JsonObject { ["name"] = "Imported", ["protocol"] = "anthropic" });
            root["providerBaseUrls"] = new JsonObject { ["Imported"] = "https://imported.example/v1" };
        });
        var provider = runtime.GetProvider("Imported");
        Assert.NotNull(provider);
        Assert.Equal(ProviderProtocol.Anthropic, provider!.Protocol);
        Assert.Equal("https://imported.example/v1", provider.BaseUrl);
        Assert.False(provider.BuiltIn);
    }
}