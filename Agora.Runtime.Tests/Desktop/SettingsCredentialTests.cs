using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SettingsCredentialTests
{
    [Fact]
    public async Task WebKeyEditsCannotReadAnotherProviderOrOverwriteReplacedCredentials()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var settings = runtime.SearchConfiguration;
        runtime.SaveWebKey("brave", "brave-fixture");
        runtime.SaveWebKey("exa", "exa-fixture");
        Assert.Null(settings.OpenWebKey("brave"));
        Assert.Null(settings.OpenWebKey("duckduckgo"));
        using var edit = settings.OpenWebKey("exa")!;
        Assert.True(edit.HasValue);
        Assert.Equal("exa-fixture", edit.Reveal());
        Assert.True(edit.TrySave("   fresh   "));
        Assert.Equal("fresh", edit.Reveal());
        runtime.SaveWebKey("exa", "replacement");
        runtime.SaveWebKey("exa", "fresh");
        Assert.False(edit.TrySave("obsolete"));
        Assert.Null(edit.Reveal());
        using var changed = settings.OpenWebKey("exa")!;
        runtime.Settings.Update(root => root["webSearchProvider"] = "brave");
        runtime.Settings.Update(root => root["webSearchProvider"] = "exa");
        Assert.Null(changed.Reveal());
        Assert.False(changed.TrySave("stale"));
        Assert.Equal("fresh", runtime.ReadWebKey("exa"));
        Assert.Equal("brave-fixture", runtime.ReadWebKey("brave"));
        runtime.Settings.Update(root => root["webSearchProvider"] = "brave");
        using var valid = settings.OpenWebKey("brave")!;
        Assert.True(valid.TrySave(""));
        Assert.False(valid.HasValue);
        valid.Dispose();
        Assert.False(valid.TrySave("late"));
        Assert.Empty(runtime.ReadWebKey("brave"));
        Assert.DoesNotContain("fixture", runtime.Settings.Read().Json);
    }

    [Fact]
    public async Task ProxyEditsRequireTheDisplayedConfigurationAndTheSelectedEndpoint()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var ui = runtime.NetworkProxy;
        var off = ui.ReadProxySettings();
        var first = off with { Enabled = true, Username = "first" };
        var second = first with { Username = "second" };
        Assert.Null(ui.OpenProxyPassword(first));
        Assert.True(ui.TryConfigureProxy(off, first));
        runtime.SaveProxyPassword(second, "second-fixture");
        Assert.Null(ui.OpenProxyPassword(second));
        using var edit = ui.OpenProxyPassword(first)!;
        Assert.False(edit.HasValue);
        Assert.True(edit.TrySave("  first-fixture  "));
        runtime.Settings.Update(root => root["other"] = "保留");
        Assert.Equal("  first-fixture  ", edit.Reveal());
        Assert.True(ui.TryConfigureProxy(first, second));
        var changed = runtime.Settings.Read();
        Assert.False(ui.TryConfigureProxy(first, first with { Bypass = "stale" }));
        Assert.Same(changed, runtime.Settings.Read());
        Assert.False(edit.TrySave("obsolete"));
        Assert.Null(edit.Reveal());
        Assert.Equal("  first-fixture  ", runtime.ReadProxyPassword(first));
        Assert.Equal("second-fixture", runtime.ReadProxyPassword(second));
        Assert.Equal("保留", changed.Element.GetProperty("other").GetString());
        Assert.DoesNotContain("fixture", changed.Json);
    }

    [Fact]
    public async Task ConcurrentPasswordEditorsCanOnlyCommitOneInitialChange()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var ui = runtime.NetworkProxy;
        var proxy = new DesktopProxySettings(true, Username: "test");
        runtime.ConfigureProxy(proxy);
        using var first = ui.OpenProxyPassword(proxy)!;
        using var second = ui.OpenProxyPassword(proxy)!;
        var token = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(Task.Run(() => first.TrySave("first"), token),
            Task.Run(() => second.TrySave("second"), token));
        Assert.Single(results, saved => saved);
        Assert.Equal(results[0] ? "first" : "second", runtime.ReadProxyPassword(proxy));
        Assert.Null((results[0] ? second : first).Reveal());
    }
}
