using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SkillToolTests
{
    private readonly InstructionFileStore store = new(DesktopRuntimeTests.Paths().Root, "skill_meta.json");

    private Task<AgentToolResult> Run(string operation, object args)
    {
        var registry = new AgentToolRegistry(InstructionTools.Saved(store, "skill", () => true, () => true));
        return registry.ExecuteAsync(new ProviderToolCall("test", "id", "skill_" + operation,
            JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SkillCatalogUsesOnlySortedNamesAndDescriptionsWhileMultiReadIncludesBodies()
    {
        Assert.Equal("", store.SkillCatalog());
        Assert.Equal("Created second.md", (await Run("create", new { name = "second", content = "two" })).Content);
        store.Create("first", "one", "  small\r\ndescription  ");
        Assert.EndsWith("\n- first.md: small description\n- second.md\n</available_skills>", store.SkillCatalog());
        using var list = JsonDocument.Parse((await Run("list", new { })).Content);
        Assert.Equal("skill_list", list.RootElement.GetProperty("type").GetString());
        Assert.Equal("first.md", list.RootElement.GetProperty("files")[0].GetProperty("name").GetString());
        var read = await Run("read", new { names = new object[] { "second", " ", new { }, "first.md" } });
        Assert.Equal("--- second ---\ntwo\n\n--- first.md ---\none", read.Content);
        Assert.Equal("one", (await Run("read", new { name = "first", names = new[] { " " } })).Content);
        Assert.True((await Run("read", new { })).IsError);
    }

    [Fact]
    public async Task EditsValidateMissingValuesBeforeWritingAndPreserveExplicitEmptyStrings()
    {
        store.Create("s", "alpha beta", "before");
        foreach (var invalid in new object[]
        {
            new { name = "s", operation = "patch", old_string = "beta", content = "wrong" },
            new { name = "s", operation = "patch", old_string = "", new_string = "wrong" },
            new { name = "s", operation = "replace" },
            new { name = "s", operation = "describe" },
            new { name = "s", operation = "rename", new_name = " " },
            new { name = "s", operation = "invalid" }
        })
        {
            var error = await Run("edit", invalid);
            Assert.True(error.IsError);
            Assert.StartsWith("Error: ", error.Content);
            Assert.Equal(new("s.md", "alpha beta", "before"), store.ReadFile("s"));
        }
        Assert.Equal("Updated s.md", (await Run("edit", new
            { name = "s", operation = " Patch ", old_string = " beta", new_string = "", content = "ignored" })).Content);
        Assert.Equal("alpha", store.Read("s"));
        Assert.Equal("No changes made.", (await Run("edit", new { name = "s", operation = "rename", new_name = "s.md" })).Content);
        Assert.Equal("Updated t.md", (await Run("edit", new { name = "s", operation = "rename", new_name = "t" })).Content);
        Assert.Equal("before", store.ReadFile("t").Description);
        Assert.False((await Run("edit", new { name = "t", operation = "describe", description = "" })).IsError);
        Assert.False((await Run("edit", new { name = "t", operation = "replace", content = "" })).IsError);
        Assert.Equal(new("t.md", "", ""), store.ReadFile("t"));
        Assert.Equal("Deleted t.md", (await Run("delete", new { name = "t" })).Content);
        Assert.Empty(store.List());
    }

    [Fact]
    public void CatalogRefreshesAfterPublishedChangesOnly()
    {
        var revisions = new List<string>();
        store.CatalogChanged += () => revisions.Add(store.SkillCatalog());
        store.Create("file", "body", "first");
        Assert.False(store.Edit("file", "describe", description: "first"));
        Assert.Throws<IOException>(() => store.Create("file", "duplicate"));
        store.Save(store.ReadFile("file"), new("edited", "body", "second"));
        store.Edit("edited", "describe", description: "third");
        store.Delete("edited");
        Assert.Collection(revisions,
            item => Assert.Contains("- file.md: first", item),
            item => Assert.Contains("- edited.md: second", item),
            item => Assert.Contains("- edited.md: third", item),
            item => Assert.Empty(item));
    }

    [Fact]
    public void FailedDeleteKeepsDescription()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = DesktopRuntimeTests.Paths().Root;
        var files = new InstructionFileStore(root, "skill_meta.json");
        files.Create("busy", "body", "description");
        using (File.OpenRead(Path.Combine(root, "busy.md")))
            Assert.ThrowsAny<IOException>(() => files.Delete("busy"));
        Assert.Equal(new("busy.md", "body", "description"), files.ReadFile("busy"));
    }
}
