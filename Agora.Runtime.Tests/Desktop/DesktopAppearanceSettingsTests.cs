using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopAppearanceSettingsTests
{
    [Fact]
    public async Task SingleRowEditsMergeIndependentChangesAndKeepUnknownAppearanceOptions()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["colorScheme"] = "FUTURE_PALETTE");
        IAppearanceSettings settings = runtime;
        var displayed = settings.ReadAppearanceOptions();
        var token = TestContext.Current.CancellationToken;
        int events = 0;
        runtime.AppearanceChanged += () => Interlocked.Increment(ref events);
        var changes = await Task.WhenAll(
            Task.Run(() => settings.TryConfigure(displayed, displayed with { ThemeMode = "DARK" }), token),
            Task.Run(() => settings.TryConfigure(displayed, displayed with { StickToBottom = false }), token));
        Assert.All(changes, Assert.True);
        Assert.Equal(2, events);
        Assert.Equal(displayed with { ThemeMode = "DARK", StickToBottom = false }, settings.ReadAppearanceOptions());
        var stored = runtime.Settings.Read();
        Assert.Equal("FUTURE_PALETTE", stored.Element.GetProperty("colorScheme").GetString());
        Assert.False(stored.Element.TryGetProperty("blurEffectsEnabled", out _));
        Assert.False(settings.TryConfigure(displayed, displayed with { ThemeMode = "LIGHT", Amoled = true }));
        Assert.Same(stored, runtime.Settings.Read());
        Assert.Equal(2, events);
    }

    [Fact]
    public async Task DefaultsAreReadOnlyAndConfigurationSurvivesReopenAndPortableCapture()
    {
        var paths = DesktopRuntimeTests.Paths();
        var desired = new DesktopAppearanceOptions("DARK", true, "OCEAN", "VIBRANT", false, true, false, false, "timeline", "bottom_sheet", false, ParseInlineDollarMath: true, CodeBlockFontSizeSp: 18);
        await using (var runtime = new DesktopRuntime(paths))
        {
            Assert.Equal(new(), runtime.ReadAppearanceOptions()); Assert.False(File.Exists(paths.Settings));
            runtime.Settings.Update(settings => settings["unrelated"] = "kept");
            runtime.ConfigureAppearance(desired); Assert.Equal(desired, runtime.ReadAppearanceOptions());
            Assert.Equal("kept", runtime.Settings.Read().Element.GetProperty("unrelated").GetString());
            var captured = NativeSettingsArchive.Capture(JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject()).Values;
            Assert.Equal("DARK", captured["themeMode"]!.GetValue<string>()); Assert.True(captured["amoledEnabled"]!.GetValue<bool>());
            Assert.Equal("OCEAN", captured["colorScheme"]!.GetValue<string>()); Assert.Equal("VIBRANT", captured["schemeStyle"]!.GetValue<string>());
            Assert.False(captured["stickToBottom"]!.GetValue<bool>()); Assert.False(captured["autoWrapCodeBlocks"]!.GetValue<bool>());
            Assert.Equal(18, captured["codeBlockFontSizeSp"]!.GetValue<int>());
            Assert.True(captured["parseInlineDollarMath"]!.GetValue<bool>());
        }
        await using var reopened = new DesktopRuntime(paths); Assert.Equal(desired, reopened.ReadAppearanceOptions());
    }

    [Fact]
    public async Task InvalidLocalChoicesNeverPublishAndInvalidStoredChoicesFallBackWithoutWriting()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths()); var before = runtime.Settings.Read();
        foreach (var invalid in new[] { new DesktopAppearanceOptions(ThemeMode: "invalid"), new(ColorScheme: "invalid"), new(SchemeStyle: "invalid"),
            new(ToolDisplay: "compact"), new(CodeBlockFontSizeSp: 9), new(CodeBlockFontSizeSp: 21), new(ToolDisplay: "invalid"), new(ThinkingDisplay: "invalid") })
        { Assert.Throws<ArgumentException>(() => runtime.ConfigureAppearance(invalid)); Assert.Equal(before, runtime.Settings.Read()); }
        runtime.Settings.Update(settings => { settings["toolCallDisplayMode"] = "compact"; settings["themeMode"] = 42; settings["colorScheme"] = "invalid"; settings["schemeStyle"] = "invalid"; });
        before = runtime.Settings.Read(); Assert.Equal(new(), runtime.ReadAppearanceOptions()); Assert.Equal(before, runtime.Settings.Read());
    }

    [Fact]
    public async Task PortableMergeAppliesAppearanceAndReplaceClearsMissingValuesWithoutEnablingExecution()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var imported = NativeSettingsArchive.Read(JsonSerializer.Deserialize<JsonElement>("""
            {"themeMode":"DARK","amoledEnabled":true,"colorScheme":"ROSE","schemeStyle":"NEUTRAL","stickToBottom":false,
             "autoWrapCodeBlocks":false,"parseInlineDollarMath":true,"shellEnabled":true,"dynamicColor":true}
            """));
        runtime.Settings.Update(settings => NativeSettingsArchive.Apply(settings, imported, false, id => id));
        var options = runtime.ReadAppearanceOptions();
        Assert.Equal("DARK", options.ThemeMode); Assert.True(options.Amoled); Assert.Equal("ROSE", options.ColorScheme);
        Assert.Equal("NEUTRAL", options.SchemeStyle); Assert.False(options.StickToBottom); Assert.False(options.AutoWrapCodeBlocks); Assert.True(options.ParseInlineDollarMath);
        Assert.False(runtime.Settings.Read().Element.GetProperty("shellEnabled").GetBoolean());
        Assert.False(runtime.Settings.Read().Element.TryGetProperty("dynamicColor", out _));
        runtime.Settings.Update(settings => NativeSettingsArchive.Apply(settings, NativeSettingsArchive.Read(JsonSerializer.Deserialize<JsonElement>("{}")), true, id => id));
        Assert.Equal(new(), runtime.ReadAppearanceOptions()); Assert.False(runtime.Settings.Read().Element.GetProperty("shellEnabled").GetBoolean());
    }
}
