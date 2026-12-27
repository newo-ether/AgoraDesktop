using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class PortableArchiveTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonArray Prompts(string text = "imported") => JsonNode.Parse("""
        [{"id":"p","title":"Prompt","content":"","systemItems":[{"type":"CUSTOM","value":"TEXT"}],
          "userItems":[{"type":"PREDEFINED","value":"prompt"},{"type":"CUSTOM","value":"suffix"}],"future":{"preserved":true}}]
        """.Replace("TEXT", text, StringComparison.Ordinal))!.AsArray();

    [Fact]
    public async Task SelectedCategoriesRoundTripWithoutConversationsAndMergePreservesLocalInstructionFiles()
    {
        var paths = DesktopRuntimeTests.Paths();
        string file = Path.Combine(paths.Root, "portable.agora");
        await using (var source = new DesktopRuntime(paths))
        {
            source.Memories.Create("same", "imported memory", "memory description");
            source.Memories.Create("new", "new memory");
            source.Skills.Create("same", "skill", "skill description");
            source.ActiveMemory.Create("active_memory", "imported active");
            source.Settings.Update(root => root["systemPrompts"] = Prompts());
            await source.ExportArchiveAsync(file, new(false, true, true), Token);
        }
        using var archive = new NativeArchive(file, Token);
        Assert.Equal(new[] { "system_prompts", "memories" }.Order(), archive.Categories.Order());
        Assert.Empty(archive.GraphEntries);
        Assert.Equal("skill", archive.ReadText("memories/skill_db/same.md"));
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Memories.Create("same", "local memory", "local description");
        target.Memories.Create("unrelated", "keep"); target.ActiveMemory.Create("active_memory", "local active");
        var preview = target.PreviewArchive(archive, Token);
        Assert.Equal(new NativeArchivePreview(0, 0, 0, 4, 1), preview);
        Assert.Equal(2, target.Memories.List().Count);
        var result = await target.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, NativeImportStrategy.Merge, NativeImportStrategy.Merge), Token);
        Assert.Equal(4, result.Memories); Assert.Equal(1, result.SystemPrompts);
        Assert.Equal("local memory", target.Memories.Read("same"));
        Assert.Equal("local description", target.Memories.List().Single(item => item.Name == "same.md").Description);
        Assert.Equal("local active", target.ActiveMemory.Read("active_memory"));
        Assert.Equal("new memory", target.Memories.Read("new")); Assert.Equal("skill", target.Skills.Read("same"));
        Assert.Equal("skill description", Assert.Single(target.Skills.List()).Description);
        Assert.True(target.Settings.Read().Element.GetProperty("systemPrompts")[0].GetProperty("future").GetProperty("preserved").GetBoolean());
        Assert.Empty(target.Store.ReadConversations());
        await target.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, NativeImportStrategy.Replace, NativeImportStrategy.Skip), Token);
        Assert.DoesNotContain(target.Memories.List(), item => item.Name == "unrelated.md");
        Assert.Equal("imported memory", target.Memories.Read("same")); Assert.Equal("imported active", target.ActiveMemory.Read("active_memory"));
    }

    [Fact]
    public async Task PromptCollisionRemapsOnlyImportedConversationAndFailedGraphRollsBackPromptCatalog()
    {
        var sourcePaths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(sourcePaths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(sourcePaths.Database)) { }
        string file = Path.Combine(sourcePaths.Root, "prompts.agora");
        await using (var source = new DesktopRuntime(sourcePaths))
        {
            source.Settings.Update(root => root["systemPrompts"] = Prompts());
            await source.SetConversationSystemPromptAsync("c", "p", Token);
            await source.ExportArchiveAsync(file, new(true, false, true), Token);
        }
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Settings.Update(root => { root["systemPrompts"] = Prompts("local"); root["activeSystemPromptId"] = "p"; });
        using (var raw = SqliteStorageSchemaTests.Open(target.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER block_archive BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected'); END");
        var selection = new NativeImportSelection(NativeImportStrategy.Merge, NativeImportStrategy.Skip, NativeImportStrategy.Merge);
        await Assert.ThrowsAsync<SqliteException>(() => target.ImportArchiveAsync(archive, selection, Token));
        Assert.Single(target.ReadSystemPrompts()); Assert.Empty(target.Store.ReadConversations());
        using (var raw = SqliteStorageSchemaTests.Open(target.Paths.Database)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER block_archive");
        await target.ImportArchiveAsync(archive, selection, Token);
        var imported = target.ReadSystemPrompts().Single(item => item.Id != "p");
        Assert.Equal("Prompt (imported)", imported.Title);
        Assert.Equal(imported.Id, target.ReadConversationSystemPromptId("c"));
        Assert.Equal("p", target.Settings.Read().Element.GetProperty("activeSystemPromptId").GetString());
        Assert.Equal("local", target.Settings.Read().Element.GetProperty("systemPrompts")[0].GetProperty("systemItems")[0].GetProperty("value").GetString());
        string roundtrip = Path.Combine(target.Paths.Root, "roundtrip.agora");
        await target.ExportArchiveAsync(roundtrip, new(true, false, true), Token);
        using var reopened = new NativeArchive(roundtrip, Token);
        await using var clean = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await clean.ImportArchiveAsync(reopened, selection, Token);
        Assert.Equal(imported.Id, clean.ReadConversationSystemPromptId("c")); Assert.Equal(2, clean.ReadSystemPrompts().Count);
    }

    [Theory]
    [InlineData("memories/memory_db/nested/file.md", "body")]
    [InlineData("memories/memory_db/CON.md", "body")]
    [InlineData("memories/memory_db/memory_meta.json", "{\"a.md\":3}")]
    [InlineData("system_prompts.json", "[{\"id\":\"p\",\"title\":\"x\",\"systemItems\":[{\"type\":\"UNKNOWN\",\"value\":\"x\"}]}]")]
    public async Task MalformedSelectedPortableCategoryIsRejectedBeforeAnyReplace(string name, string content)
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "invalid.agora");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            Write(zip, "manifest.json", "{\"agora_export_version\":6,\"categories\":[\"memories\",\"system_prompts\"]}");
            Write(zip, "memories/active_memory.md", "would replace");
            Write(zip, "system_prompts.json", name == "system_prompts.json" ? content : "[]");
            if (name != "system_prompts.json") Write(zip, name, content);
        }
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Memories.Create("preserved", "body"); target.ActiveMemory.Create("active_memory", "preserved active");
        target.Settings.Update(root => root["systemPrompts"] = Prompts("local"));
        await Assert.ThrowsAnyAsync<Exception>(() => target.ImportArchiveAsync(archive,
            new(NativeImportStrategy.Skip, NativeImportStrategy.Replace, NativeImportStrategy.Replace), Token));
        Assert.Equal("body", target.Memories.Read("preserved")); Assert.Equal("preserved active", target.ActiveMemory.Read("active_memory"));
        Assert.Single(target.ReadSystemPrompts());
    }

    [Fact]
    public async Task MemoryPublicationFailureRollsBackItsWholeCategoryWithoutHidingOtherImportedCategories()
    {
        var sourcePaths = DesktopRuntimeTests.Paths();
        string file = Path.Combine(sourcePaths.Root, "partial.agora");
        await using (var source = new DesktopRuntime(sourcePaths))
        {
            source.Memories.Create("new", "new memory"); source.Skills.Create("blocked", "skill");
            source.Settings.Update(root => root["systemPrompts"] = Prompts());
            await source.ExportArchiveAsync(file, new(false, true, true), Token);
        }
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Memories.Create("original", "original memory"); target.Skills.Create("original", "original skill");
        target.ActiveMemory.Create("active_memory", "original active");
        Directory.CreateDirectory(Path.Combine(target.Paths.Root, "skills", "skill_db", "blocked.md"));
        var result = await target.ImportArchiveAsync(archive,
            new(NativeImportStrategy.Skip, NativeImportStrategy.Replace, NativeImportStrategy.Merge), Token);
        Assert.Contains(result.Warnings, warning => warning.StartsWith("Memories category failed:", StringComparison.Ordinal));
        Assert.Equal(0, result.Memories); Assert.Equal(1, result.SystemPrompts);
        Assert.Equal("original memory", target.Memories.Read("original")); Assert.Single(target.Memories.List());
        Assert.Equal("original skill", target.Skills.Read("original")); Assert.Single(target.Skills.List());
        Assert.Equal("original active", target.ActiveMemory.Read("active_memory"));
        Assert.Single(target.ReadSystemPrompts());
    }

    [Fact]
    public void InstructionImportPreflightsAndRestoresOriginalFilesWhenPublicationFails()
    {
        string root = DesktopRuntimeTests.Paths().Root; Directory.CreateDirectory(root);
        var store = new InstructionFileStore(root, "meta.json"); store.Create("original", "body", "description");
        Directory.CreateDirectory(Path.Combine(root, "blocked.md"));
        Assert.Throws(OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException), () => store.Import([new("added.md", "new"), new("blocked.md", "fail")], true));
        Assert.Equal(new StoredInstructionFile("original.md", "body", "description"), Assert.Single(store.Capture()));
        Assert.Throws<InvalidDataException>(() => store.Import([new("A.md", "a"), new("a.MD", "b")], true));
        Assert.Equal("body", store.Read("original"));
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(content);
    }
}
