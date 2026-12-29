using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderVaultIsolationTests
{
    private static readonly DesktopProviderInfo Source =
        new("Fixture", ProviderProtocol.OpenAiChat, "https://fixture.invalid/v1", false, []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedPreferencesCanCommitWhileTheVaultIsBusy(bool removing)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        vault.Pause = true;
        var save = Task.Run(() =>
        {
            if (removing) runtime.DeleteProvider(Source.Name);
            else runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one");
        }, token);
        Task? preference = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            preference = Task.Run(() =>
            {
                started.SetResult();
                runtime.Settings.Update(root => root["appLanguage"] = "pl");
            }, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await preference.WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.False(save.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(save, preference ?? Task.CompletedTask);
        }
        Assert.Equal("pl", runtime.Settings.Language.Read());
        Assert.Equal(removing ? null : "edited", runtime.GetProviderKey(Source.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedAddressOrKeyCatalogAbortsTheEditAndRestoresOnlyItsVaultWrites(bool address)
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        using var edit = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        edit.ChangeKey("one", "New", "edited");
        vault.AfterWrite = _ =>
        {
            vault.AfterWrite = null;
            runtime.Settings.Update(root =>
            {
                if (address) root["providers"]!.AsArray().Last()!["baseUrl"] = "https://changed.invalid";
                else root["providerKeys"]![Source.Name]!["keys"]![0]!["name"] = "Updated";
            });
        };
        Assert.False(edit.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
        Assert.Equal(address ? "https://changed.invalid" : Source.BaseUrl, runtime.GetProvider(Source.Name)!.BaseUrl);
        Assert.Equal(address ? "Primary" : "Updated", runtime.ReadProviderKeys(Source.Name).Single().Name);
        Assert.Equal("initial", runtime.GetProviderKey(Source.Name));
        Assert.Equal("initial", vault.Get(Source.Name));
        Assert.True(edit.KeysChanged);
    }

    [Fact]
    public async Task ReentrantReadersSeeOnlyPublishedKeysAndAnotherProviderCanCommitIndependently()
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        using var concurrent = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        concurrent.ChangeKey("one", "Concurrent", "concurrent");
        string? observed = null;
        bool? saved = null;
        vault.AfterWrite = _ =>
        {
            vault.AfterWrite = null;
            observed = runtime.GetProviderKey(Source.Name);
            saved = concurrent.TrySave(Source.Name, Source.Protocol, Source.BaseUrl);
            runtime.SaveProviderDraft(null, Source with { Name = "Other" }, [new("two", "Other", "second")], "two");
        };
        runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one");
        Assert.Equal("initial", observed);
        Assert.False(saved);
        Assert.Equal("edited", runtime.GetProviderKey(Source.Name));
        Assert.Equal("second", runtime.GetProviderKey("Other"));
        Assert.Null(concurrent.ReadForEdit("one"));
    }

    [Fact]
    public async Task FailureAfterAnIndependentKeyReplacementDoesNotCompensateOverTheNewerValue()
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        var before = runtime.Settings.Read().Json;
        vault.AfterWrite = target =>
        {
            if (target != Source.Name) return;
            vault.AfterWrite = null;
            vault.Set(Source.Name + "\u001fone", "independent");
            throw new IOException("Injected failure");
        };
        Assert.Throws<IOException>(() =>
            runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one"));
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Equal("independent", runtime.GetProviderKey(Source.Name));
        Assert.Equal("initial", vault.Get(Source.Name));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("keys")]
    [InlineData("chat")]
    [InlineData("remote")]
    [InlineData("refresh")]
    [InlineData("sync")]
    public async Task UnrelatedSchedulingAndReplacementCanProceedWhileReadingCredentials(string projection)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        var model = new DesktopModelReference("OpenAI", "x");
        runtime.SetProviderKey(model.Provider, "old");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        vault.PauseNextRead = true;
        string? Refresh()
        {
            runtime.RefreshProviderBindings();
            return runtime.ActiveConfiguration?.BearerToken;
        }
        using var client = new HttpClient(new UnexpectedNetwork());
        var reading = Task.Run(async () => projection switch
        {
            "sync" => (await runtime.SyncProviderModelsAsync(model.Provider, client, token)).Error,
            "refresh" => Refresh(),
            "chat" => runtime.ReadChatModels(model.Prefixed).Configuration?.BearerToken,
            "keys" => runtime.ReadProviderKeys(model.Provider).Single().Secret,
            "remote" => System.Text.Json.JsonSerializer.Serialize(runtime.FiloModels()),
            _ => runtime.GetProviderKey(model.Provider)
        }, token);
        Task? mutation = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mutation = Task.Run(() =>
            {
                started.SetResult();
                Assert.Equal("old", runtime.ActiveConfiguration?.BearerToken);
                if (projection == "remote") runtime.DeleteProvider(model.Provider);
                else runtime.SetProviderKey(model.Provider, "next");
            }, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await mutation.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(reading.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(reading, mutation ?? Task.CompletedTask);
        }
        var value = await reading;
        if (projection == "remote") Assert.DoesNotContain(model.Prefixed, value);
        else if (projection == "sync") Assert.Contains("changed", value);
        else Assert.Equal("next", value);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("edit")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("keys")]
    public async Task SchedulingSeesOnlyPublishedCredentialsWhileAVaultMutationWaits(string operation)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SetFetchedModels(Source.Name, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        using var editor = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        using var concurrent = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        editor.ChangeKey("one", "Primary", "next");
        concurrent.ChangeKey("one", "Primary", "stale");
        vault.Pause = true;
        var save = Task.Run(() =>
        {
            switch (operation)
            {
                case "delete": runtime.DeleteProvider(Source.Name); break;
                case "rename": runtime.RenameProvider(Source.Name, "Other"); break;
                case "keys": runtime.SetProviderKey(Source.Name, "next"); break;
                case "edit": Assert.True(editor.TrySave(Source.Name, Source.Protocol, Source.BaseUrl)); break;
                default: runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "next")], "one"); break;
            }
        }, token);
        Task? scheduler = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler = Task.Run(() =>
            {
                entered.SetResult();
                Assert.Equal("old", runtime.ActiveConfiguration?.BearerToken);
                Assert.Equal("old", runtime.GetProviderKey(Source.Name));
                Assert.Equal("old", runtime.ReadChatModels(model.Prefixed).Configuration?.BearerToken);
                Assert.False(concurrent.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
            }, token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await scheduler.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(save.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(save, scheduler ?? Task.CompletedTask);
        }
        Assert.Equal(operation is "delete" or "rename" ? null : "next", runtime.GetProviderKey(Source.Name));
        if (operation == "rename") Assert.Equal("old", runtime.GetProviderKey("Other"));
        else Assert.Equal(operation == "delete" ? null : "next", runtime.ActiveConfiguration?.BearerToken);
    }

    [Fact]
    public async Task ShutdownJoinsAVaultWriteAndRejectsFurtherMutations()
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        vault.Pause = true;
        var write = Task.Run(() => runtime.SetProviderKey(Source.Name, "next"), token);
        Task? closing = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            closing = runtime.DisposeAsync().AsTask();
            Assert.Same(closing, runtime.DisposeAsync().AsTask());
            Assert.False(closing.IsCompleted);
            vault.Pause = false;
            Assert.Throws<ObjectDisposedException>(() => runtime.SetProviderKey("OpenAI", "x"));
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(write, closing ?? Task.CompletedTask);
        }
        Assert.Equal("next", vault.Get(Source.Name));
        Assert.Null(vault.Get("OpenAI"));
    }

    private sealed class UnexpectedNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A changed credential must not reach the transport.");
    }

    private sealed class PausedVault(CancellationToken token) : IProviderKeyVault, IDisposable
    {
        private readonly MemoryProviderKeyVault inner = new();
        internal bool Pause;
        internal Action<string>? AfterWrite;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Continue { get; } = new();
        internal bool PauseNextRead;
        public string? Get(string provider)
        {
            var value = inner.Get(provider);
            if (PauseNextRead)
            {
                PauseNextRead = false;
                Entered.TrySetResult();
                Continue.Wait(token);
            }
            return value;
        }
        public void Set(string provider, string? secret)
        {
            if (Pause)
            {
                Entered.TrySetResult();
                Continue.Wait(token);
            }
            inner.Set(provider, secret);
            AfterWrite?.Invoke(provider);
        }
        public void Delete(string provider) => Set(provider, null);
        public void Dispose() => Continue.Dispose();
    }
}
