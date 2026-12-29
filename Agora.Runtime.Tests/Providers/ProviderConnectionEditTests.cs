using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderConnectionEditTests
{
    private static readonly DesktopProviderInfo Source =
        new("Example", ProviderProtocol.OpenAiChat, "https://one.invalid/v1", false, []);

    [Fact]
    public async Task AnOldListRowCannotOpenTheReplacementConnectionOrRestoreItsOldAddress()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IProviderCatalogEditor catalog = runtime;
        runtime.SaveProviderDraft(null, Source, [new("a", "Primary", "first-fixture")], "a");
        using var edit = catalog.BeginConnectionEdit(Source)!;
        Assert.Equal("first-fixture", edit.ReadForEdit("a"));
        var updated = Source with { BaseUrl = "https://two.invalid/v1" };
        runtime.SaveProviderDraft(Source.Name, updated, [new("a", "Primary", "second-fixture")], "a");
        var stored = runtime.Settings.Read();
        Assert.Null(catalog.BeginConnectionEdit(Source));
        Assert.Null(edit.ReadForEdit("a"));
        Assert.False(edit.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
        Assert.Same(stored, runtime.Settings.Read());
        Assert.Equal("second-fixture", runtime.GetProviderKey(Source.Name));
        Assert.Equal(updated.BaseUrl, runtime.GetProvider(Source.Name)!.BaseUrl);
    }

    [Fact]
    public async Task MultipleKeyEditsStayLocalUntilSaveAndKeepUnrelatedModelAndMetadataChanges()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IProviderCatalogEditor catalog = runtime;
        runtime.SaveProviderDraft(null, Source, [new("one", "A", "short"), new("two", "B", "original-fixture")], "one");
        using var edit = catalog.BeginConnectionEdit(Source)!;
        Assert.Equal("••••••••", edit.Keys[0].Preview);
        Assert.False(edit.KeysChanged);
        edit.Select("two");
        edit.ChangeKey("two", "主密钥", "edited-fixture");
        edit.ChangeKey(null, "Temporary", "temporary-fixture");
        Assert.True(edit.KeysChanged);
        edit.Remove(edit.Keys.Last().Id);
        Assert.Equal("short", runtime.GetProviderKey(Source.Name));
        runtime.SetFetchedModels(Source.Name, ["new-model"]);
        runtime.Settings.Update(root =>
        {
            root["providers"]!.AsArray().Last()!["futureProvider"] = "future";
            root["providerKeys"]![Source.Name]!["futureCatalog"] = true;
            root["providerKeys"]![Source.Name]!["keys"]![1]!["futureKey"] = "保留";
        });
        Assert.True(edit.TrySave("Renamed", Source.Protocol, Source.BaseUrl));
        Assert.False(edit.TrySave("Renamed", Source.Protocol, Source.BaseUrl));
        Assert.Empty(edit.Keys);
        Assert.Null(runtime.GetProviderKey(Source.Name));
        Assert.Equal("edited-fixture", runtime.GetProviderKey("Renamed"));
        Assert.Equal("new-model", Assert.Single(runtime.ReadFetchedModels()["Renamed"]));
        var saved = runtime.Settings.Read();
        Assert.DoesNotContain("fixture", saved.Json);
        var info = saved.Element.GetProperty("providerKeys").GetProperty("Renamed");
        Assert.True(info.GetProperty("futureCatalog").GetBoolean());
        Assert.Equal("保留", info.GetProperty("keys")[1].GetProperty("futureKey").GetString());
        Assert.Equal("future", saved.Element.GetProperty("providers").EnumerateArray().Last().GetProperty("futureProvider").GetString());
    }

    [Fact]
    public async Task ARecreatedConnectionAndCancelledEditCannotCommitAnOlderDraft()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IProviderCatalogEditor catalog = runtime;
        runtime.SaveProviderDraft(null, Source, [new("key", "Primary", "old-fixture")], "key");
        using var stale = catalog.BeginConnectionEdit(Source)!;
        stale.ChangeKey("key", "Primary", "wrong");
        runtime.DeleteProvider(Source.Name);
        runtime.SaveProviderDraft(null, Source, [new("key", "Primary", "old-fixture")], "key");
        Assert.False(stale.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
        var cancelled = catalog.BeginConnectionEdit(Source)!;
        cancelled.Remove("key");
        cancelled.Dispose();
        Assert.False(cancelled.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
        Assert.Empty(cancelled.Keys);
        Assert.Equal("old-fixture", runtime.GetProviderKey(Source.Name));
    }

    [Fact]
    public async Task ConcurrentEditorsCannotCombineOneAddressWithAnotherEditorsKey()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IProviderCatalogEditor catalog = runtime;
        runtime.SaveProvider(Source);
        using var first = catalog.BeginConnectionEdit(Source)!;
        using var second = catalog.BeginConnectionEdit(Source)!;
        first.ChangeKey(null, "A", "secret-a");
        second.ChangeKey(null, "B", "secret-b");
        var token = TestContext.Current.CancellationToken;
        var saved = await Task.WhenAll(
            Task.Run(() => first.TrySave(Source.Name, Source.Protocol, "https://a.invalid"), token),
            Task.Run(() => second.TrySave(Source.Name, Source.Protocol, "https://b.invalid"), token));
        Assert.Single(saved, result => result);
        Assert.Equal(saved[0] ? "secret-a" : "secret-b", runtime.GetProviderKey(Source.Name));
        Assert.Equal(saved[0] ? "https://a.invalid" : "https://b.invalid", runtime.GetProvider(Source.Name)!.BaseUrl);
    }
}
