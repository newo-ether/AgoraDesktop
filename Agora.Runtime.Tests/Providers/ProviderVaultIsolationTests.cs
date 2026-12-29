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

    private sealed class PausedVault(CancellationToken token) : IProviderKeyVault, IDisposable
    {
        private readonly MemoryProviderKeyVault inner = new();
        internal bool Pause;
        internal Action<string>? AfterWrite;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Continue { get; } = new();
        public string? Get(string provider) => inner.Get(provider);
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
