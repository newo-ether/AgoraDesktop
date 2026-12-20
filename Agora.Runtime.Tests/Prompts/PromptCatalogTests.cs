using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class PromptCatalogTests
{
    private static JsonObjectPayload Draft(string title)
    {
        var value = JsonNode.Parse(DesktopRuntime.CreateSystemPromptDraft().Json)!.AsObject();
        value["title"] = title; return new(value.ToJsonString());
    }
    private static string Id(JsonObjectPayload value) => value.Element.GetProperty("id").GetString()!;

    [Fact]
    public async Task DesktopSeedsDefaultOnceAndHonorsExplicitRemoval()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Settings.Update(settings => settings["appLanguage"] = "en");
            runtime.InitializeDefaultSystemPrompt();
            var prompt = Assert.Single(runtime.ReadSystemPrompts());
            Assert.Equal("Default", prompt.Title);
            var saved = runtime.Settings.Read();
            runtime.InitializeDefaultSystemPrompt();
            Assert.Equal(saved, runtime.Settings.Read());
            Assert.Equal(prompt.Id, saved.Element.GetProperty("activeSystemPromptId").GetString());
            var definition = runtime.ReadSystemPromptDefinition(prompt.Id);
            Assert.Contains("memory_catalog", definition.Json);
            runtime.DeleteSystemPrompt(prompt.Id, definition);
        }
        await using var reopened = new DesktopRuntime(paths);
        reopened.InitializeDefaultSystemPrompt();
        Assert.Empty(reopened.ReadSystemPrompts());
    }

    [Fact]
    public async Task SavingTransformsCurrentCatalogPreservesUnknownFieldsAndDefaultsAndRejectsStaleTarget()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var a = Draft("Alpha"); runtime.SaveSystemPromptDefinition(a);
        string id = Id(a); var opened = runtime.ReadSystemPromptDefinition(id);
        var b = Draft("Beta"); runtime.SaveSystemPromptDefinition(b); runtime.SetDefaultSystemPrompt(Id(b));
        runtime.Settings.Update(settings => settings["unrelated"] = "retained");
        var edit = JsonNode.Parse(opened.Json)!.AsObject(); edit["title"] = "Edited";
        runtime.SaveSystemPromptDefinition(new(edit.ToJsonString()), opened);
        Assert.Equal(2, runtime.ReadSystemPrompts().Count);
        Assert.Equal("Edited", runtime.ReadSystemPrompts().Single(item => item.Id == id).Title);
        Assert.Equal(Id(b), runtime.Settings.Read().Element.GetProperty("activeSystemPromptId").GetString());
        Assert.Equal("retained", runtime.Settings.Read().Element.GetProperty("unrelated").GetString());
        var before = runtime.Settings.Read();
        Assert.Throws<InvalidOperationException>(() => runtime.SaveSystemPromptDefinition(new(edit.ToJsonString()), opened));
        Assert.Throws<InvalidOperationException>(() => runtime.DeleteSystemPrompt(id, opened));
        Assert.Equal(before, runtime.Settings.Read());
    }

    [Fact]
    public async Task ParallelAdditionsAreNotLostAndDeleteDefaultUsesCurrentFirstSurvivor()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            var drafts = Enumerable.Range(0, 12).Select(index => Draft("Prompt " + index)).ToArray();
            await Task.WhenAll(drafts.Select(draft => Task.Run(() => runtime.SaveSystemPromptDefinition(draft))));
            Assert.Equal(12, runtime.ReadSystemPrompts().Count);
            string active = runtime.Settings.Read().Element.GetProperty("activeSystemPromptId").GetString()!;
            runtime.DeleteSystemPrompt(active, runtime.ReadSystemPromptDefinition(active));
            Assert.Equal(11, runtime.ReadSystemPrompts().Count);
            Assert.Equal(runtime.ReadSystemPrompts()[0].Id, runtime.Settings.Read().Element.GetProperty("activeSystemPromptId").GetString());
        }
        await using var reopened = new DesktopRuntime(paths); Assert.Equal(11, reopened.ReadSystemPrompts().Count);
    }

    [Fact]
    public async Task MalformedCatalogAndPublicationFailureNeverOverwriteExistingData()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(settings => settings["systemPrompts"] = JsonNode.Parse("[{\"id\":\"broken\"}]"));
        var before = runtime.Settings.Read(); var draft = Draft("New");
        Assert.Throws<InvalidDataException>(() => runtime.SaveSystemPromptDefinition(draft));
        Assert.Throws<InvalidDataException>(() => runtime.SetDefaultSystemPrompt("broken"));
        Assert.Equal(before, runtime.Settings.Read());
        runtime.Settings.Update(settings => settings["systemPrompts"] = new JsonArray()); before = runtime.Settings.Read();
        using (var held = new FileStream(runtime.Paths.Settings, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(() => runtime.SaveSystemPromptDefinition(draft));
            Assert.True(failure is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(before, runtime.Settings.Read());
    }

    [Fact]
    public void LegacyEditorDraftAndDuplicationPreserveTemplateOrderAndProtectOnePromptMarker()
    {
        var legacy = new JsonObjectPayload("{\"id\":\"old\",\"title\":\"Old\",\"content\":\"system\",\"future\":9,\"userPrependItems\":[{\"type\":\"CUSTOM\",\"value\":\"before\"}],\"userPostpendItems\":[{\"type\":\"CUSTOM\",\"value\":\"after\"}]}");
        var draft = DesktopRuntime.CreateSystemPromptDraft(legacy, duplicate: true);
        Assert.NotEqual("old", Id(draft)); Assert.Equal("Old Copy", draft.Element.GetProperty("title").GetString());
        var user = draft.Element.GetProperty("userItems").EnumerateArray().ToArray();
        Assert.Equal(new[] { "before", "prompt", "after" }, user.Select(item => item.GetProperty("value").GetString()));
        Assert.Equal(3, user.Select(item => item.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(9, draft.Element.GetProperty("future").GetInt32());
        var compiled = PromptTemplate.Compile(draft.Element, new Dictionary<string, string>());
        Assert.Equal("system", compiled.System); Assert.Equal("before", compiled.UserBefore); Assert.Equal("after", compiled.UserAfter);
        Assert.Equal(1, draft.Element.GetProperty("assistantItems").GetArrayLength());
    }

    [Fact]
    public async Task BuiltInIsOnlyDraftUntilSaveAndExportRetainsNewCatalog()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var draft = DesktopRuntime.CreateSystemPromptDraft(builtIn: true);
        Assert.Empty(runtime.ReadSystemPrompts()); Assert.False(File.Exists(runtime.Paths.Settings));
        var entry = JsonNode.Parse(draft.Json)!.AsObject(); entry["title"] = "Default";
        runtime.SaveSystemPromptDefinition(new(entry.ToJsonString()));
        var compiled = PromptTemplate.Compile(runtime.ReadSystemPromptDefinition(Id(draft)).Element,
            new Dictionary<string, string> { ["active_memory"] = "private fixture", ["skill_catalog"] = "fixture catalog" });
        Assert.Contains("private fixture", compiled.System); Assert.Contains("fixture catalog", compiled.System);
        Assert.Contains("\\( ... \\)", compiled.System);
        Assert.Single(runtime.ReadSystemPrompts());
        string archivePath = Path.Combine(runtime.Paths.Root, "prompts.agora");
        await runtime.ExportArchiveAsync(archivePath, new(false, false, true, false), TestContext.Current.CancellationToken);
        using var archive = new NativeArchive(archivePath, TestContext.Current.CancellationToken);
        Assert.Single(archive.ReadJson("system_prompts.json").EnumerateArray());
    }
}
