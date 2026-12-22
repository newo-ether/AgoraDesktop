using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopContextSettingsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultsAreReadOnlyAndExplicitConfigurationSurvivesReopenAndPortableCapture()
    {
        var paths = DesktopRuntimeTests.Paths();
        var desired = new DesktopContextOptions(8192, false, true, 75, 6, false, "summary-model", "Custom summary instructions");
        await using (var runtime = new DesktopRuntime(paths))
        {
            Assert.Equal(new(), runtime.ReadContextOptions());
            Assert.False(File.Exists(paths.Settings));
            runtime.Settings.Update(settings => settings["unrelated"] = "preserved");
            runtime.ConfigureContext(desired);
            Assert.Equal(desired, runtime.ReadContextOptions());
            Assert.Equal(8192, runtime.ReadGenerationDefaults().ContextWindow);
            Assert.Equal("preserved", runtime.Settings.Read().Element.GetProperty("unrelated").GetString());
            var settings = System.Text.Json.Nodes.JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject();
            var captured = NativeSettingsArchive.Capture(settings);
            Assert.Equal(8192, captured.Values["contextTokenBudget"]!.GetValue<int>());
            Assert.False(captured.Values["visualizeContextRollout"]!.GetValue<bool>());
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(desired, reopened.ReadContextOptions());
        var usage = await reopened.EstimateContextAsync("empty", new(new Uri("http://127.0.0.1:1/"), "model"), Token);
        Assert.Equal(8192, usage.TokenBudget);
        Assert.Equal(75, usage.CompactThresholdPercent);
        Assert.True(usage.CompactEnabled);
    }

    [Theory]
    [InlineData("legacy custom prompt")]
    [InlineData("  ")]
    public async Task UpgradeResetsOnlyCompactPromptOnceAndKeepsLaterEdits(string previous)
    {
        var paths = DesktopRuntimeTests.Paths();
        new DesktopSettingsStore(paths).Update(root =>
        {
            root["contextCompactPrompt"] = previous;
            root["contextCompactRetainCount"] = 5;
            root["contextCompactPreserveSystemPrompt"] = false;
            root["contextCompactModel"] = "saved";
            root["other"] = 42;
        });
        await using (var runtime = new DesktopRuntime(paths))
        {
            Assert.Equal(new DesktopContextOptions(RetainCount: 5, PreserveSystemPrompt: false, Model: "saved"), runtime.ReadContextOptions());
            var settings = runtime.Settings.Read();
            Assert.Equal(CompactDefaults.Prompt, settings.Element.GetProperty("contextCompactPrompt").GetString());
            Assert.Equal(42, settings.Element.GetProperty("other").GetInt32());
            var captured = NativeSettingsArchive.Capture(System.Text.Json.Nodes.JsonNode.Parse(settings.Json)!.AsObject());
            Assert.Equal(CompactDefaults.Prompt, captured.Values["contextCompactPrompt"]!.GetValue<string>());
            Assert.False(captured.Values.ContainsKey("desktopCompactControlV1"));
            runtime.Settings.Update(root => root["contextCompactPrompt"] = "after upgrade");
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal("after upgrade", reopened.ReadContextOptions().Prompt);
        reopened.Settings.Update(root => root["contextCompactPrompt"] = " \n");
        Assert.Equal(CompactDefaults.Prompt, reopened.ReadContextOptions().Prompt);
    }

    [Fact]
    public async Task FirstManualCompactOnFreshInstallSurvivesRestart()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
            runtime.SaveCompactDialog("new custom", 4, true, null);
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(new DesktopContextOptions(RetainCount: 4, Prompt: "new custom"), reopened.ReadContextOptions());
    }

    [Fact]
    public async Task InvalidContextDraftNeverMutatesSettings()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var initial = runtime.Settings.Read();
        foreach (var invalid in new[] { new DesktopContextOptions(Window: 1), new(Window: 1048577), new(ThresholdPercent: 49),
            new(ThresholdPercent: 101), new(RetainCount: -1), new(Prompt: " "), new(Model: " ") })
        {
            Assert.ThrowsAny<ArgumentException>(() => runtime.ConfigureContext(invalid));
            Assert.Equal(initial, runtime.Settings.Read());
        }
    }

    [Fact]
    public async Task ConfiguredWindowAndRetainedIdsUseActualRequestTrimmingWithoutMutatingHistory()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var configuration = new OpenAiChatConfiguration(server.Endpoint, "model");
        var first = await runtime.SendAsync("c", "old:" + new string('x', 40000), configuration, token: Token);
        await first!.Completion.WaitAsync(Token); await server.NextRequestAsync(Token);
        runtime.ConfigureContext(new(Window: 4096));
        var next = await runtime.SendAsync("c", "new user", configuration, token: Token);
        await next!.Completion.WaitAsync(Token);
        using var request = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.DoesNotContain("old:", request.RootElement.GetRawText());
        Assert.Contains("new user", request.RootElement.GetRawText());
        var graph = runtime.Store.ReadSnapshot("c")!;
        var retained = await runtime.RetainedContextMessageIdsAsync("c", configuration, Token);
        Assert.All(graph.Messages.Where(row => row.RunId == first.Identity.RunId), row => Assert.DoesNotContain(row.Id, retained));
        Assert.All(graph.Messages.Where(row => row.RunId == next.Identity.RunId), row => Assert.Contains(row.Id, retained));
        Assert.Contains(graph.Messages, row => row.Payload.Json.Contains("old:"));
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(graph.Conversation, after.Conversation);
        Assert.Equal(graph.Messages, after.Messages);
        Assert.Equal(graph.Runs, after.Runs);
        Assert.Equal(graph.MessageSelections, after.MessageSelections);
        Assert.Equal(graph.RunSelections, after.RunSelections);
    }
}
