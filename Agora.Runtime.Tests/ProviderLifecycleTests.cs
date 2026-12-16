using System.Net;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderLifecycleTests
{
    private static readonly DesktopModelReference Chat = new("OpenAI", "chat:latest");
    private static void Configure(DesktopRuntime runtime)
    {
        runtime.CommitProviderKeys("OpenAI", [new("a", "Primary", "original-test-secret")], "a");
        runtime.SetFetchedModels("OpenAI", [Chat.Model]);
        runtime.SetEnabledModels([Chat]);
        runtime.SelectProviderModel(Chat);
    }

    [Fact]
    public async Task IndependentRuntimesCanDeleteTheSameBuiltInWithoutTouchingEachOther()
    {
        await using var first = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await using var second = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(first);
        Assert.Null(second.GetProviderKey("OpenAI"));
        second.DeleteProvider("OpenAI");
        Assert.Equal("original-test-secret", first.GetProviderKey("OpenAI"));
    }

    [Fact]
    public async Task FetchedSelectionSurvivesCustomEditsRenameRestartAndMissingMirror()
    {
        var paths = DesktopRuntimeTests.Paths();
        var vault = new MemoryProviderKeyVault();
        var renamed = Chat with { Provider = "Renamed" };
        await using (var runtime = new DesktopRuntime(paths, providerVault: vault))
        {
            Configure(runtime);
            runtime.SetProviderModels("OpenAI", ["custom", Chat.Model]);
            runtime.SetProviderModels("OpenAI", ["custom"]);
            runtime.SetModelAlias(Chat, "Preferred");
            runtime.RenameProvider("OpenAI", "Renamed");
            Assert.Equal(renamed, Assert.Single(runtime.ReadEnabledModels()));
            Assert.Equal("Preferred", Assert.Single(runtime.ReadModelAliases()).Value);
            Assert.Equal("Preferred", runtime.ReadModelAliases()[renamed.Prefixed]);
            Assert.Equal(Chat.Model, Assert.Single(runtime.ReadFetchedModels()["Renamed"]));
            Assert.Null(vault.Get("OpenAI"));
            Assert.Null(vault.Get("OpenAI\u001fa"));
            Assert.Equal("original-test-secret", vault.Get("Renamed"));
            Assert.DoesNotContain("original-test-secret", runtime.Settings.Read().Json);
        }
        vault.Delete("Renamed");
        await using var reopened = new DesktopRuntime(paths, providerVault: vault);
        reopened.RefreshProviderBindings();
        Assert.Equal(Chat.Model, reopened.ActiveConfiguration?.Model);
        Assert.Equal("original-test-secret", reopened.ActiveConfiguration?.BearerToken);
        Assert.Null(vault.Get("Renamed"));
        reopened.DeleteProvider("Renamed");
        Assert.Null(reopened.ActiveConfiguration);
        Assert.Empty(reopened.ReadEnabledModels());
        Assert.Empty(reopened.ReadModelAliases());
        Assert.Empty(reopened.ReadFetchedModels());
        Assert.Null(vault.Get("Renamed\u001fa"));
        Assert.False(reopened.Settings.Read().Element.TryGetProperty("activeProvider", out _));
    }

    [Fact]
    public async Task EditingConnectionAndSwitchingOrRemovingKeysRefreshesActiveModel()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime);
        var provider = runtime.GetProvider("OpenAI")!;
        var edited = provider with { BaseUrl = "https://changed.example/v1", Protocol = ProviderProtocol.OpenAiResponses };
        DesktopProviderKeyEntry[] keys = [new("a", "First", "key-a"), new("b", "Second", "key-b")];
        runtime.SaveProviderDraft("OpenAI", edited, keys, "b");
        Assert.Equal("https://changed.example/v1/responses", runtime.ActiveConfiguration?.Endpoint.AbsoluteUri);
        Assert.Equal(ProviderProtocol.OpenAiResponses, runtime.ActiveConfiguration?.Protocol);
        Assert.Equal("key-b", runtime.ActiveConfiguration?.BearerToken);
        runtime.CommitProviderKeys("OpenAI", keys, "a");
        Assert.Equal("key-a", runtime.ActiveConfiguration?.BearerToken);
        runtime.CommitProviderKeys("OpenAI", [], null);
        Assert.Null(runtime.ActiveConfiguration);
        Assert.Throws<InvalidOperationException>(() => runtime.SelectProviderModel(Chat));
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("resync")]
    public async Task RevocationAlsoBlocksLateAutomationRegistration(string action)
    {
        using var handler = new ControlledHandler();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        Configure(runtime);
        var stale = runtime.ActiveConfiguration!;
        if (action == "disable") runtime.SetEnabledModels([]);
        else if (action == "delete") runtime.DeleteProvider("OpenAI");
        else runtime.SetFetchedModels("OpenAI", []);
        Assert.Null(runtime.ActiveConfiguration);
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("activeModel", out _));
        runtime.RegisterAutomationProvider(stale);
        runtime.Automation.SaveTask(new("t", "Timer", "input", "0 0 1 1 *", null, Chat.Model, "", "UTC", true), DateTimeOffset.UtcNow);
        handler.Release.SetResult();
        await runtime.RunTaskNowAsync("t");
        Assert.Equal("failed", Assert.Single(runtime.Automation.History).Status);
        Assert.False(handler.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task FetchedRefreshPreservesEnabledCustomModelsAndRejectsDisabledRestore()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime);
        runtime.SetProviderModels("OpenAI", [Chat.Model]);
        runtime.SetFetchedModels("OpenAI", []);
        Assert.Equal(Chat, Assert.Single(runtime.ReadEnabledModels()));
        Assert.NotNull(runtime.ActiveConfiguration);
        runtime.Settings.Update(root => root.Remove("enabledModels"));
        runtime.RefreshProviderBindings();
        Assert.Null(runtime.ActiveConfiguration);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("replace")]
    public async Task SyncCannotPublishAcrossConnectionChanges(string change)
    {
        using var handler = new ControlledHandler();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime);
        var provider = runtime.GetProvider("OpenAI")!;
        var token = TestContext.Current.CancellationToken;
        var pending = runtime.SyncProviderModelsAsync("OpenAI", client, token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(("api.openai.com", "original-test-secret"), handler.Sent);
        if (change == "replace") runtime.DeleteProvider("OpenAI");
        runtime.SaveProviderDraft(change == "replace" ? null : "OpenAI", provider with { BaseUrl = "https://new.example" },
            [new("b", "New", "replacement")], "b");
        handler.Release.SetResult();
        Assert.Null((await pending).Models);
        Assert.DoesNotContain("remote", runtime.ReadFetchedModels().Values.SelectMany(list => list));
        Assert.NotNull((await runtime.SyncProviderModelsAsync("OpenAI", client, token)).Models);
        Assert.Equal(("new.example", "replacement"), handler.Sent);
        Assert.Equal("remote", Assert.Single(runtime.ReadFetchedModels()["OpenAI"]));
    }

    [Theory]
    [InlineData("write")]
    [InlineData("delete")]
    [InlineData("settings")]
    public async Task FailedDraftRestoresAllTargetsAndLeavesOriginalSelection(string failure)
    {
        var paths = DesktopRuntimeTests.Paths();
        var vault = new FailingVault();
        await using var runtime = new DesktopRuntime(paths, providerVault: vault);
        Configure(runtime);
        var before = runtime.Settings.Read().Json;
        var edited = runtime.GetProvider("OpenAI")! with { Name = "Renamed" };
        void Save()
        {
            using var file = failure == "settings" ? File.Open(paths.Settings, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            vault.FailOn = failure switch { "write" => "Renamed", "delete" => "OpenAI", _ => null };
            runtime.SaveProviderDraft("OpenAI", edited, [new("b", "New", "replacement")], "b");
        }
        if (failure == "settings") Assert.Throws<UnauthorizedAccessException>(Save);
        else Assert.Throws<IOException>(Save);
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Equal("original-test-secret", vault.Get("OpenAI"));
        Assert.Equal("original-test-secret", vault.Get("OpenAI\u001fa"));
        Assert.Null(vault.Get("Renamed"));
        Assert.Null(vault.Get("Renamed\u001fb"));
        Assert.Equal("original-test-secret", runtime.ActiveConfiguration?.BearerToken);
    }

    [Fact]
    public async Task MissingModelListIsAnErrorAndPreservesTheLastValidSelection()
    {
        using var handler = new ControlledHandler { Body = """{"error":"temporary failure"}""" };
        handler.Release.SetResult();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime);
        var result = await runtime.SyncProviderModelsAsync("OpenAI", client, TestContext.Current.CancellationToken);
        Assert.NotNull(result.Error);
        Assert.Equal(Chat.Model, runtime.ActiveConfiguration?.Model);
        Assert.Equal(Chat, Assert.Single(runtime.ReadEnabledModels()));
    }

    [Fact]
    public async Task ConflictingNamesAndInvalidDraftLeaveCatalogAndAllCredentialsUntouched()
    {
        var vault = new MemoryProviderKeyVault();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        Configure(runtime);
        vault.Set("Occupied", "unrelated");
        var before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => runtime.RenameProvider("OpenAI", "Occupied"));
        Assert.Throws<InvalidOperationException>(() => runtime.RenameProvider("OpenAI", "google"));
        Assert.Throws<ArgumentException>(() => runtime.CommitProviderKeys("OpenAI",
            [new("a", "One", "first"), new("A", "Two", "second")], "a"));
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Equal("unrelated", vault.Get("Occupied"));
        Assert.Equal("original-test-secret", vault.Get("OpenAI"));
    }

    private sealed class FailingVault : IProviderKeyVault
    {
        private readonly MemoryProviderKeyVault inner = new();
        public string? FailOn;
        public string? Get(string name) => inner.Get(name);
        public void Set(string name, string? value)
        {
            inner.Set(name, value);
            if (name != FailOn) return;
            FailOn = null;
            throw new IOException("Injected vault error");
        }
        public void Delete(string name) => Set(name, null);
    }

    private sealed class ControlledHandler : HttpMessageHandler
    {
        public string Body { get; init; } = """{"data":[{"id":"remote"}]}""";
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (string Host, string? Key) Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Sent = (request.RequestUri!.Host, request.Headers.Authorization?.Parameter);
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent(Body) };
        }
    }
}
