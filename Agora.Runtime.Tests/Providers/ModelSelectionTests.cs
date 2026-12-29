using System.Net;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ModelSelectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DesktopModelReference One = new("Local", "alpha:free");
    private static readonly DesktopModelReference Two = new("Local", "beta");
    private static readonly DesktopModelReference Three = new("Other", "alpha:free");
    private static IModelSelection View(DesktopRuntime runtime) => ((IModelSettings)runtime).ReadSelection();

    private static void Seed(DesktopRuntime runtime)
    {
        runtime.SaveProvider(new("Local", ProviderProtocol.OpenAiChat, "https://local.example/v1", false,
            [One.Model, Two.Model]));
        runtime.SaveProvider(new("Other", ProviderProtocol.OpenAiChat, "https://other.example/v1", false, [Three.Model]));
        runtime.SetEnabledModels([]);
    }

    [Fact]
    public async Task TwoClicksFromTheSameViewKeepBothRowsUnknownEntriesAndTheFirstDefault()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime);
        runtime.Settings.Update(root =>
        {
            root["enabledModels"] = new JsonArray("future-wire-entry");
            root["future"] = new JsonObject { ["unchanged"] = 1 };
        });
        var view = View(runtime);
        await Task.WhenAll(Task.Run(() => view.SetEnabled(One, true), Ct), Task.Run(() => view.SetEnabled(Two, true), Ct));
        var enabled = runtime.ReadEnabledModels();
        Assert.Equal(2, enabled.Count);
        Assert.Contains(One, enabled);
        Assert.Contains(Two, enabled);
        Assert.Equal(enabled[0], View(runtime).Active);
        Assert.Equal(enabled[0].Model, runtime.ActiveConfiguration?.ApiModel);
        var result = view.SetEnabled(enabled[0], false);
        Assert.Equal(enabled[1], result.Selected);
        Assert.Equal(enabled[1], View(runtime).Active);
        Assert.Equal(enabled[1].Model, runtime.ActiveConfiguration?.ApiModel);
        view.SetEnabled(enabled[1], false);
        Assert.Empty(runtime.ReadEnabledModels());
        Assert.Null(View(runtime).Active);
        Assert.Null(runtime.ActiveConfiguration);
        var root = runtime.Settings.Read().Element;
        Assert.Equal("future-wire-entry", root.GetProperty("enabledModels").EnumerateArray().Single().GetString());
        Assert.Equal(1, root.GetProperty("future").GetProperty("unchanged").GetInt32());
    }

    [Fact]
    public async Task AnUnconfiguredModelCanBeEnabledButDoesNotBecomeUsable()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime);
        var missing = new DesktopModelReference("OpenAI", "example");
        runtime.SetFetchedModels(missing.Provider, [missing.Model]);
        var view = View(runtime);
        Assert.True(view.SetEnabled(missing, true).Unavailable);
        Assert.Null(View(runtime).Active);
        Assert.Equal(One, view.SetEnabled(One, true).Selected);
        Assert.True(view.SetEnabled(One, false).Unavailable);
        Assert.Equal(missing, Assert.Single(runtime.ReadEnabledModels()));
        Assert.Null(runtime.ActiveConfiguration);
        Assert.Null(View(runtime).Active);
    }

    [Fact]
    public async Task PickerHonorsConcurrentSelectionAndWriteFailureLeavesBothFieldsUntouched()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime);
        runtime.SetEnabledModels([One, Two, Three]);
        runtime.SelectProviderModel(One);
        var view = View(runtime);
        runtime.SelectProviderModel(Two);
        var before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => view.SelectDefault(Three));
        var attributes = File.GetAttributes(runtime.Paths.Settings);
        try
        {
            File.SetAttributes(runtime.Paths.Settings, attributes | FileAttributes.ReadOnly);
            Assert.Throws<UnauthorizedAccessException>(() => view.SetEnabled(Two, false));
        }
        finally { File.SetAttributes(runtime.Paths.Settings, attributes); }
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Equal(Two.Model, runtime.ActiveConfiguration?.ApiModel);
        View(runtime).SelectDefault(Three);
        Assert.Equal("other.example", runtime.ActiveConfiguration?.Endpoint.Host);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("key")]
    [InlineData("endpoint")]
    public async Task AQueuedSyncAndOldRowsCannotUseAChangedConnection(string change)
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Seed(runtime);
        runtime.SetEnabledModels([One, Three]);
        runtime.SelectProviderModel(One);
        var view = View(runtime);
        Assert.Contains(Three.Provider, view.ConfiguredProviders());
        var other = runtime.GetProvider(Three.Provider)!;
        if (change == "replace")
        {
            runtime.DeleteProvider(Three.Provider);
            runtime.SaveProvider(other);
            runtime.SetEnabledModels([One, Three]);
        }
        else if (change == "key") runtime.SetProviderKey(Three.Provider, "synthetic");
        else runtime.SaveProvider(other with { BaseUrl = "https://new.example/v1" });
        Assert.Throws<InvalidOperationException>(() => view.SetEnabled(Three, false));
        Assert.Throws<InvalidOperationException>(() => view.SelectDefault(Three));
        Assert.Null((await view.SyncProviderModelsAsync(Three.Provider, Ct)).Models);
        Assert.Empty(handler.Hosts);
        Assert.Throws<InvalidOperationException>(() => view.SaveCustomModel(One, null));
        Assert.True(view.SetEnabled(One, false).Unavailable);
        Assert.Null(runtime.ActiveConfiguration);
        var current = View(runtime);
        Assert.NotNull((await current.SyncProviderModelsAsync(Three.Provider, Ct)).Models);
        Assert.Equal(change == "endpoint" ? "new.example" : "other.example", Assert.Single(handler.Hosts));
        current.SelectDefault(Three);
        Assert.Equal(Three, View(runtime).Active);
    }

    [Fact]
    public async Task OldEditorAndDeletionCannotTouchARecreatedModelOrReplacementProvider()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime);
        var before = View(runtime);
        runtime.SaveCustomModel(One, null);
        runtime.SaveCustomModel(null, One);
        Assert.Throws<InvalidOperationException>(() => before.SaveCustomModel(One, null));
        Assert.Throws<InvalidOperationException>(() => before.SaveCustomModel(One, One, "stale alias"));
        var moving = View(runtime);
        var other = runtime.GetProvider(Three.Provider)!;
        runtime.DeleteProvider(other.Name);
        runtime.SaveProvider(other);
        var destination = Three with { Model = "destination" };
        Assert.Throws<InvalidOperationException>(() => moving.SaveCustomModel(One, destination));
        Assert.Throws<InvalidOperationException>(() => moving.SaveCustomModel(null, destination));
        Assert.Contains(One.Model, runtime.GetProvider(One.Provider)!.Models);
        View(runtime).SaveCustomModel(One, destination, "新名称");
        Assert.Equal("新名称", View(runtime).Names.Alias(destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisjointFieldUpdatesMergeButCompetingChangesKeepTheCurrentValue(bool custom)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Seed(runtime);
        var model = One;
        if (!custom)
        {
            model = One with { Model = "fetched" };
            runtime.SetFetchedModels(model.Provider, [model.Model]);
        }
        void Save(IModelSelection view, string alias, bool show, ModelContextEdit? context = null)
        {
            if (custom) view.SaveCustomModel(model, model, alias, show, context);
            else view.SetModelAlias(model, alias, show, context);
        }
        var first = View(runtime);
        runtime.SetModelAlias(model, "", context: new(32768));
        Save(first, "模型名", true);
        Assert.Equal(32768, runtime.ModelContextOverride(model));
        var second = View(runtime);
        runtime.SetModelAlias(model, "اسم", false);
        Save(second, "模型名", true, new(4096));
        Assert.Equal("اسم", View(runtime).Names.RawAlias(model));
        Assert.False(runtime.ModelProviderNameOverride(model));
        Assert.Equal(4096, runtime.ModelContextOverride(model));
        var saved = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => Save(second, "other", true));
        Assert.Throws<InvalidOperationException>(() => Save(second, "模型名", true, new(16384)));
        if (custom) Assert.Throws<InvalidOperationException>(() => second.SaveCustomModel(model, null));
        Assert.Equal(saved, runtime.Settings.Read().Json);
    }

    [Fact]
    public async Task AccountSyncIsNeverForwardedToAnotherLoginOrCustomProviderWithTheSameName()
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        const string name = DeepSeekAccount.ProviderDisplayName;
        var credentials = new MemoryOAuthCredentialStore();
        credentials.Write("""{"token":"synthetic"}""");
        var accounts = (IProviderAccounts)runtime;
        void Login() => runtime.SetAccountsForTest(deepSeek: new DeepSeekAccount(credentials, http, "1.0.0", "https://platform.example"));
        Login();
        var state = accounts.GetAccount(name)!.State;
        var old = accounts.CaptureAccountSync(name, state)!;
        var view = View(runtime);
        Login();
        Assert.Null(accounts.CaptureAccountSync(name, state));
        Assert.Null((await old.SyncProviderModelsAsync(name, Ct)).Models);
        Assert.Null((await view.SyncProviderModelsAsync(name, Ct)).Models);
        runtime.DeleteProvider(name);
        runtime.SaveProvider(new(name, ProviderProtocol.OpenAiChat, "https://custom.example/v1", false, []));
        var automatic = accounts.CaptureAccountSync(name, accounts.GetAccount(name)!.State)!;
        Assert.Null((await automatic.SyncProviderModelsAsync(name, Ct)).Models);
        Assert.Empty(handler.Hosts);
        Assert.NotNull((await View(runtime).SyncProviderModelsAsync(name, Ct)).Models);
        Assert.Equal("custom.example", Assert.Single(handler.Hosts));
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"model"}]}""")
            });
        }
    }
}
