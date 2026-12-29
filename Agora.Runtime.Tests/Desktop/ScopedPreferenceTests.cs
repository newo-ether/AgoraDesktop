using System.Text.Json.Nodes;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ScopedPreferenceTests
{
    private static DesktopSettingsStore Create()
    {
        var store = new DesktopSettingsStore(DesktopRuntimeTests.Paths());
        store.Update(root => root["future"] = new JsonObject { ["label"] = "保留 · محفوظ", ["values"] = new JsonArray(1, 2) });
        return store;
    }

    private static void AssertFuture(DesktopSettingsStore store)
    {
        var future = store.Read().Element.GetProperty("future");
        Assert.Equal("保留 · محفوظ", future.GetProperty("label").GetString());
        Assert.Equal(2, future.GetProperty("values").GetArrayLength());
    }

    [Fact]
    public async Task ConcurrentTogglesAndTargetAdditionsReadInsideTheWriteTransaction()
    {
        var store = Create();
        var token = TestContext.Current.CancellationToken;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            var images = store.Images;
            await start.Task.WaitAsync(token);
            images.Generation.Toggle();
            images.ChangeTargets(["OpenAI:" + i, "Shared:模型"]);
        }, token)).ToArray();
        start.SetResult();
        await Task.WhenAll(work);
        Assert.False(store.Images.Generation.Enabled);
        Assert.False(store.Read().Element.GetProperty("imageGenEnabled").GetBoolean());
        Assert.Equal(9, store.Images.Targets().Count);
        Assert.Contains("Shared:模型", store.Images.Targets());
        AssertFuture(store);
    }

    [Fact]
    public async Task AStaleFieldCannotOverwriteTheWinnerAndDoesNotRepublishTheDocument()
    {
        var token = TestContext.Current.CancellationToken;
        var store = Create();
        var first = store.Images.Size;
        var second = store.Images.Size;
        var writes = await Task.WhenAll(Task.Run(() => first.TrySet(null, "2048x1024"), token),
            Task.Run(() => second.TrySet(null, "512x768"), token));
        Assert.Single(writes, success => success);
        var current = store.Read();
        Assert.Equal(writes[0] ? "2048x1024" : "512x768", current.Element.GetProperty("imageGenSize").GetString());
        Assert.False(second.TrySet(null, "obsolete"));
        Assert.Same(current, store.Read());
        Assert.True(store.Images.LongEdge.TrySet(2048, 99999));
        Assert.True(store.Images.BatchSize.TrySet(3, -2));
        Assert.Equal(8192, store.Images.LongEdge.Read());
        Assert.Equal(1, store.Images.BatchSize.Read());
        AssertFuture(store);
    }

    [Fact]
    public void AgentRecommendationAndDeletionUseOneCurrentTargetSet()
    {
        var store = Create();
        var agents = store.Agents;
        agents.ChangeModels(["A:one", "B:two"]);
        Assert.True(agents.TryRecommend(null, "A:one"));
        Assert.False(agents.TryRecommend(null, "B:two"));
        agents.ChangeModels(["C:three"], "A:one");
        Assert.False(agents.TryRecommend(null, "A:one"));
        var root = store.Read().Element;
        Assert.False(root.TryGetProperty("subagentRecommendedModel", out _));
        Assert.Equal(["B:two", "C:three"], root.GetProperty("subagentEnabledModels").EnumerateArray().Select(v => v.GetString()));
        AssertFuture(store);
    }

    [Fact]
    public void PermissionsAndTitleWritesRetainLinkedKeysDefaultsAndPortableRestrictions()
    {
        var store = Create();
        store.Update(root =>
        {
            root["accessSkills"] = true;
            root["accessSkillsModify"] = false;
            root["portableSuppressedExecution"] = new JsonArray("automationToolsEnabled", "shellEnabled");
        });
        Assert.True(store.Instructions.Skills.Enabled);
        store.Instructions.SavedMemories.Toggle();
        Assert.False(store.Read().Element.GetProperty("accessSkillsModify").GetBoolean());
        store.Instructions.Skills.Toggle();
        Assert.False(store.Instructions.Skills.Enabled);
        store.Instructions.Skills.Toggle();
        store.Automation.Toggle();
        Assert.True(store.Titles.Automatic.Enabled);
        Assert.True(store.Titles.Prompt.TrySet(null, "same prompt"));
        Assert.False(store.Titles.Prompt.TrySet(null, "old prompt"));
        Assert.True(store.Titles.Prompt.TrySet("same prompt", "  "));
        var root = store.Read().Element;
        Assert.False(root.GetProperty("accessSavedMemories").GetBoolean());
        Assert.True(root.GetProperty("accessSkillsModify").GetBoolean());
        Assert.True(root.GetProperty("automationToolsEnabled").GetBoolean());
        Assert.Equal("shellEnabled", Assert.Single(root.GetProperty("portableSuppressedExecution").EnumerateArray()).GetString());
        Assert.False(root.TryGetProperty("titleGenerationPrompt", out _));
        AssertFuture(store);
    }
}
