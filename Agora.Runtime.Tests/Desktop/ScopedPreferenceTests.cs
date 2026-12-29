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
        var displayed = store.Images.Generation.Read();
        var work = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            var images = store.Images;
            await start.Task.WaitAsync(token);
            var saved = images.Generation.TryChange(displayed);
            images.ChangeTargets(["OpenAI:" + i, "Shared:模型"]);
            return saved;
        }, token)).ToArray();
        start.SetResult();
        Assert.Single(await Task.WhenAll(work), saved => saved);
        Assert.True(store.Images.Generation.Enabled);
        Assert.True(store.Read().Element.GetProperty("imageGenEnabled").GetBoolean());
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
    public void DelayedSearchChangesKeepAnImportedAddressAndAnIndependentlyUpdatedLimit()
    {
        var store = Create();
        var web = store.WebSearch;
        var history = store.ConversationSearch;
        Assert.True(web.Enabled.Enabled);
        Assert.True(history.Access.Enabled);
        Assert.True(web.Provider.TrySet(null, "searxng"));
        Assert.True(web.BaseUrl.TrySet(null, "https://old.invalid"));
        var displayed = web.BaseUrl.Read();
        store.Update(root =>
        {
            root["webSearchProvider"] = "exa";
            root["webSearchBaseUrl"] = "https://new.invalid/搜索";
            root["searchMatchLimit"] = 20;
        });
        var updated = store.Read();
        Assert.False(web.Provider.TrySet("searxng", "brave"));
        Assert.False(web.BaseUrl.TrySet(displayed, "https://obsolete.invalid"));
        Assert.False(history.Limit.TrySet(10, 5));
        Assert.Same(updated, store.Read());
        Assert.True(history.Context.TrySet(8, 24));
        Assert.True(web.Limit.TrySet(5, 7));
        Assert.Equal(20, history.Limit.Read());
        Assert.Equal("https://new.invalid/搜索", web.BaseUrl.Read());
        Assert.Equal("exa", web.Provider.Read());
        Assert.Equal(24, store.Read().Element.GetProperty("searchContextWindow").GetInt32());
        Assert.Equal(7, store.Read().Element.GetProperty("webSearchNumResults").GetInt32());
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
        Assert.True(store.Instructions.SavedMemories.TryChange(store.Instructions.SavedMemories.Read()));
        Assert.False(store.Read().Element.GetProperty("accessSkillsModify").GetBoolean());
        Assert.True(store.Instructions.Skills.TryChange(store.Instructions.Skills.Read()));
        Assert.False(store.Instructions.Skills.Enabled);
        Assert.True(store.Instructions.Skills.TryChange(store.Instructions.Skills.Read()));
        Assert.True(store.Automation.TryChange(store.Automation.Read()));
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

    [Fact]
    public void StaleRevokeNeverRegrantsRightsAndLinkedPermissionChangesInvalidateAnOldGrant()
    {
        var store = Create();
        var skills = store.Instructions.Skills;
        store.Update(root => { root["accessSkills"] = true; root["accessSkillsModify"] = true; });
        var on = skills.Read();
        Assert.True(skills.TryChange(on));
        var revoked = store.Read();
        Assert.False(skills.TryChange(on));
        Assert.Same(revoked, store.Read());
        Assert.False(skills.Enabled);
        Assert.False(revoked.Element.GetProperty("accessSkillsModify").GetBoolean());
        var off = skills.Read();
        store.Update(root => root["accessSkillsModify"] = true);
        Assert.False(skills.TryChange(off));
        Assert.False(skills.Enabled);
        Assert.True(skills.TryChange(skills.Read()));
        Assert.True(skills.Enabled);
        Assert.True(skills.TryChange(skills.Read()));
        Assert.False(skills.Enabled);
        Assert.False(store.Read().Element.GetProperty("accessSkillsModify").GetBoolean());
        AssertFuture(store);
    }
}
