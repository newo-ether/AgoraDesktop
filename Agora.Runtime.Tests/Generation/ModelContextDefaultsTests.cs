using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ModelContextDefaultsTests
{
    [Fact]
    public void EveryBundledEntryCanBeLookedUpWithoutGuessingPrefixes()
    {
        var assembly = typeof(ModelContextDefaults).Assembly;
        var keys = new HashSet<string>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(r => r.StartsWith("Context/") && r.EndsWith(".tsv")))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            while (reader.ReadLine() is { } line)
            {
                var row = line.Split('\t');
                var split = row[0].Split('|');
                var model = new DesktopModelReference(split.Length == 1 ? "Relay" : split[0], split[^1]);
                Assert.True(keys.Add(row[0]), row[0]);
                Assert.True(ModelContextDefaults.Automatic(model) == int.Parse(row[1]), row[0]);
            }
        }
        Assert.Equal(10180, keys.Count);
        Assert.Equal(16385, ModelContextDefaults.Automatic(new("Relay", "models/route/GPT-3.5-TURBO:free")));
        Assert.Null(ModelContextDefaults.Automatic(new("Relay", "gpt-3.5-turbo-private")));
        Assert.Equal(1_000_000, ModelContextDefaults.Automatic(new("Qwen", "deepseek-v4-flash-0731")));
    }

    [Theory]
    [InlineData("128", 128)]
    [InlineData(" １２８k ", 131072)]
    [InlineData("2M", 2097152)]
    [InlineData("100000000", 100000000)]
    [InlineData("100000001", null)]
    [InlineData("127", null)]
    [InlineData("1.5K", null)]
    [InlineData("99999999999M", null)]
    public void ParsesAndroidTokenInput(string text, int? expected) => Assert.Equal(expected, ModelContextDefaults.Parse(text));

    [Fact]
    public async Task SwitchingModelRepricesDraftWhileChatOverrideWinsAndResetRestoresAutomatic()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var first = new DesktopModelReference("Relay", "gpt-3.5-turbo");
        var second = new DesktopModelReference("Relay", "unknown");
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid/v1", false, [first.Model, second.Model]));
        runtime.SetEnabledModels([first, second]);
        var one = runtime.ReadChatModels(first.Prefixed).Configuration!;
        var two = runtime.ReadChatModels(second.Prefixed).Configuration!;
        var token = TestContext.Current.CancellationToken;
        async Task<int> Price(OpenAiChatConfiguration config) => (await runtime.EstimateContextAsync("draft", config, token)).TokenBudget;
        Assert.Equal(16385, await Price(one));
        Assert.Equal(262144, await Price(two));
        runtime.SetModelAlias(first, "unknown", context: new(2_000_123));
        runtime.SetModelAlias(first, "another name");
        Assert.Equal(2_000_123, await Price(one));
        Assert.Equal(262144, await Price(two));
        Assert.Null(runtime.ModelContextOverride(new("Other", first.Model)));
        var catalog = JsonSerializer.SerializeToElement(runtime.Filo.Models.Read(), JsonSerializerOptions.Web);
        var entry = catalog.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == first.Prefixed);
        Assert.Equal(2_000_123, entry.GetProperty("composer").GetProperty("defaults").GetProperty("contextWindow").GetInt32());
        await runtime.SetGenerationParametersAsync("draft", new(8192), token);
        Assert.Equal(8192, await Price(one));
        Assert.Equal(8192, await Price(two));
        await runtime.SetGenerationParametersAsync("draft", new(), token);
        Assert.Equal(2_000_123, await Price(one));
        runtime.SetModelAlias(first, null, context: new(null));
        Assert.Equal(16385, await Price(one));
        Assert.Null(runtime.ReadGenerationParameters("draft").ContextWindow);
    }

    [Fact]
    public async Task CustomModelMovesAndDeletesTheSettingAndArchivesKeepOnlyExplicitOverrides()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid/v1", false, []));
        var old = new DesktopModelReference("Relay", "before");
        var next = new DesktopModelReference("Relay", "after");
        runtime.SaveCustomModel(null, old, context: new(123456));
        runtime.SaveCustomModel(old, next);
        Assert.Null(runtime.ModelContextOverride(old));
        Assert.Equal(123456, runtime.ModelContextOverride(next));
        var settings = JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject();
        var exported = NativeSettingsArchive.Capture(settings);
        Assert.Equal(123456, exported.Values["modelContextWindows"]![next.Prefixed]!.GetValue<int>());
        var restored = new JsonObject();
        NativeSettingsArchive.Apply(restored, exported, true, id => id);
        Assert.Equal(123456, restored["modelContextWindows"]![next.Prefixed]!.GetValue<int>());
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.SetModelAlias(next, "bad", context: new(127)));
        Assert.Equal(123456, runtime.ModelContextOverride(next));
        runtime.SaveCustomModel(next, null);
        Assert.Null(runtime.ModelContextOverride(next));
    }
}
