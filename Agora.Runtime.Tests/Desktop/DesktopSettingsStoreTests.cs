using System.Text.Json;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopSettingsStoreTests
{
    [Fact]
    public void AdmissionReusesOnlyTheLastObservedPublishedSnapshot()
    {
        var paths = DesktopRuntimeTests.Paths();
        var store = new DesktopSettingsStore(paths);
        var missing = store.Read();
        Assert.True(store.IsCurrent(missing));
        store.Update(root => root["appLanguage"] = "pl");
        Assert.False(store.IsCurrent(missing));
        var published = store.Read();
        Assert.True(store.IsCurrent(published));
        Assert.Throws<InvalidOperationException>(() => store.Update(_ => throw new InvalidOperationException()));
        Assert.True(store.IsCurrent(published));
        store.Update(root => root["appLanguage"] = "en");
        store.Update(root => root["appLanguage"] = "pl");
        Assert.False(store.IsCurrent(published));
        var sameValue = store.Read();
        Assert.Equal(published, sameValue);
        Assert.True(store.IsCurrent(sameValue));
        File.WriteAllText(paths.Settings, "{");
        Assert.ThrowsAny<JsonException>(() => store.Read());
        Assert.False(store.IsCurrent(sameValue));
        File.WriteAllText(paths.Settings, published.Json);
        var restored = store.Read();
        Assert.True(store.IsCurrent(restored));
        File.Delete(paths.Settings);
        store.Read();
        Assert.False(store.IsCurrent(restored));
    }

    [Fact]
    public void CachedPayloadInvalidatesOnUpdateExternalWriteAndDelete()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        var store = new DesktopSettingsStore(paths);
        Assert.Equal(1, store.Read().Element.GetProperty("version").GetInt32());
        Assert.False(File.Exists(paths.Settings));

        store.Update(settings => settings["themeMode"] = "DARK");
        Assert.Equal("DARK", store.Read().Element.GetProperty("themeMode").GetString());

        File.WriteAllText(paths.Settings, """{"version":1,"themeMode":"LIGHT","external":true}""");
        File.SetLastWriteTimeUtc(paths.Settings, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("LIGHT", store.Read().Element.GetProperty("themeMode").GetString());
        Assert.True(store.Read().Element.GetProperty("external").GetBoolean());

        File.Delete(paths.Settings);
        Assert.Equal(1, store.Read().Element.GetProperty("version").GetInt32());
        Assert.False(store.Read().Element.TryGetProperty("themeMode", out _));
    }
}
