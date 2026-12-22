using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class PortableSettingsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();
    private static NativeSettingsSnapshot Read(string json) => NativeSettingsArchive.Read(JsonSerializer.Deserialize<JsonElement>(json));

    [Fact]
    public void ReadStripsSecretsAndDeviceStateAndRetainsEverySupportedCompositeField()
    {
        var snapshot = Read("""
            {"shellEnabled":true,"proxyPassword":"secret","backupEnabled":true,"localModels":["device-path"],
             "customFontPath":"C:/device/font.ttf","customProviders":[{"id":"provider-id","name":"Provider","protocol":"anthropic","legacyNames":["old"],"responsesApiEnabled":true,"anthropicCacheEnabled":true,"anthropicCacheTtl":"5m","apiKey":"secret"}],
             "shellDevices":[{"id":"s","name":"Server","description":"Desc","type":"conch","serverUrl":"https://server.invalid","conchPublicKey":"public","sshHost":"host","sshPort":22,"sshUser":"user","sshHostKey":"public","apiKey":"secret","sshPassword":"secret"}],
             "mcpServers":[{"id":"m","name":"MCP","url":"https://mcp.invalid","enabled":true,"transport":"sse","disabledTools":["x"],"headers":{"Authorization":"secret"}}],
             "remoteEmbeddingModels":[{"id":"e","name":"Embedding","type":"REMOTE","remoteModelName":"embed","remoteBaseUrl":"https://embed.invalid","batchSize":8,"remoteApiKey":"secret","localFilePath":"device-path"}]}
            """);
        string json = snapshot.Values.ToJsonString();
        Assert.DoesNotContain("secret", json); Assert.DoesNotContain("device-path", json);
        Assert.False(snapshot.Values.ContainsKey("customFontPath")); Assert.False(snapshot.Values.ContainsKey("backupEnabled"));
        Assert.Equal("public", snapshot.Values["shellDevices"]![0]!["sshHostKey"]!.GetValue<string>());
        Assert.True(snapshot.Values["customProviders"]![0]!["responsesApiEnabled"]!.GetValue<bool>());
        Assert.Equal("embed", snapshot.Values["remoteEmbeddingModels"]![0]!["remoteModelName"]!.GetValue<string>());
        Assert.Contains(snapshot.Warnings, warning => warning.Contains("headers", StringComparison.Ordinal));
    }

    [Fact]
    public void MergePreservesAbsentSettingsAndMergesMapsSetsAndRecordsWithoutActivatingConnections()
    {
        var settings = Object("""
            {"version":1,"contextTokenBudget":3000,"shellEnabled":true,"automationToolsEnabled":true,"accessSkillsModify":false,
             "mcpServers":[{"id":"desktop","endpoint":"https://desktop.invalid"}],"conchServers":[{"id":"desktop"}],
             "portableSettings":{"customModels":["old"],"modelAliases":{"old":"Old"},"mcpServers":[{"id":"local","name":"Keep","url":"https://keep.invalid"}]}}
            """);
        var result = NativeSettingsArchive.Apply(settings, Read("""
            {"blurEffectsEnabled":false,"customModels":["new","old"],"modelAliases":{"new":"New"},
             "mcpServers":[{"id":"new","name":"New","url":"https://new.invalid","enabled":true}]}
            """), false, id => id);
        Assert.Equal(3000, settings["contextTokenBudget"]!.GetValue<int>());
        Assert.True(settings["shellEnabled"]!.GetValue<bool>()); Assert.True(settings["automationToolsEnabled"]!.GetValue<bool>());
        Assert.False(settings["blurEffectsEnabled"]!.GetValue<bool>()); Assert.False(settings["accessSkillsModify"]!.GetValue<bool>());
        Assert.Equal(new[] { "old", "new" }, result.Values["customModels"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(2, result.Values["modelAliases"]!.AsObject().Count); Assert.Equal(2, result.Values["mcpServers"]!.AsArray().Count);
        Assert.Equal("desktop", settings["mcpServers"]![0]!["id"]!.GetValue<string>());
        Assert.Contains(result.Warnings, warning => warning.Contains("without activation", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplaceResetsOnlyPortableFieldsAndExplicitNullClearsRatherThanRestoringLegacyValue()
    {
        var settings = Object("""
            {"version":1,"contextTokenBudget":3000,"blurEffectsEnabled":false,"accessSkillsModify":false,"activeSystemPromptId":"p",
             "drawerPinned":true,"backupEnabled":true,"localModels":["local"],"credentialReference":"private","systemPrompts":[],
             "portableSettings":{"defaultTemperature":1.5,"modelAliases":{"old":"Old"},"remoteEmbeddingModels":[]}}
            """);
        var result = NativeSettingsArchive.Apply(settings, Read("{\"defaultTemperature\":null,\"activeSystemPromptId\":null}"), true, id => id);
        Assert.False(settings.ContainsKey("contextTokenBudget")); Assert.False(settings.ContainsKey("blurEffectsEnabled"));
        Assert.False(settings.ContainsKey("accessSkillsModify")); Assert.Null(settings["activeSystemPromptId"]);
        Assert.True(result.Values.ContainsKey("defaultTemperature")); Assert.Null(result.Values["defaultTemperature"]);
        Assert.False(settings["shellEnabled"]!.GetValue<bool>()); Assert.False(settings["automationToolsEnabled"]!.GetValue<bool>());
        Assert.False(result.Values.ContainsKey("modelAliases")); Assert.True(settings["backupEnabled"]!.GetValue<bool>());
        Assert.Equal("private", settings["credentialReference"]!.GetValue<string>()); Assert.NotNull(settings["systemPrompts"]);
    }

    [Fact]
    public void ProviderNameCollisionKeepsLocalIdentityAndRemapsAllImportedModelPreferences()
    {
        const string localId = "custom-provider-11111111-1111-4111-8111-111111111111";
        const string importedId = "custom-provider-22222222-2222-4222-8222-222222222222";
        var settings = Object("{\"version\":1,\"portableSettings\":{\"customProviders\":[{\"id\":\"" + localId + "\",\"name\":\"Provider\",\"legacyNames\":[\"OldLocal\"],\"anthropicCacheEnabled\":false,\"anthropicCacheTtl\":\"5m\"}],\"modelAliases\":{\"unrelated:model\":\"Keep\"}}}");
        var imported = Read("""
            {"customProviders":[{"id":"ID","name":"provider","protocol":"anthropic","legacyNames":["Legacy"]}],
             "selectedModel":"ID:model","customModels":["Legacy:model"],"enabledModels":["ID:model"],
             "imageTranscriptionEnabledModels":["ID:model"],"modelAliases":{"ID:model":"Imported"},
             "modelProviderNames":{"Legacy:model":false},"providerBaseUrls":{"provider":"https://provider.invalid"},
             "contextCompactModel":"ID:compact"}
            """.Replace("ID", importedId, StringComparison.Ordinal));
        var merged = NativeSettingsArchive.Apply(settings, imported, false, id => id).Values;
        var record = Assert.Single(merged["customProviders"]!.AsArray())!.AsObject();
        Assert.Equal(localId, record["id"]!.GetValue<string>()); Assert.Equal("Provider", record["name"]!.GetValue<string>());
        Assert.True(record["anthropicCacheEnabled"]!.GetValue<bool>()); Assert.Equal("1h", record["anthropicCacheTtl"]!.GetValue<string>());
        Assert.Equal(localId + ":model", merged["selectedModel"]!.GetValue<string>());
        Assert.Equal(localId + ":compact", settings["contextCompactModel"]!.GetValue<string>());
        Assert.Equal(2, merged["modelAliases"]!.AsObject().Count); Assert.Equal("Imported", merged["modelAliases"]![localId + ":model"]!.GetValue<string>());
        Assert.False(merged["modelProviderNames"]![localId + ":model"]!.GetValue<bool>());
        Assert.Equal("https://provider.invalid", merged["providerBaseUrls"]!["Provider"]!.GetValue<string>());
        foreach (string key in new[] { "customModels", "enabledModels", "imageTranscriptionEnabledModels" })
            Assert.Equal(localId + ":model", Assert.Single(merged[key]!.AsArray())!.GetValue<string>());
        Assert.Equal(importedId + ":model", imported.Values["selectedModel"]!.GetValue<string>());
    }

    [Fact]
    public async Task GenerationDefaultsActivateOnlyAfterValidatedImportAndRoundTripFromTheirRuntimeOwner()
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "defaults.agora");
        WriteArchive(file, "{\"defaultTemperature\":0.4,\"defaultMaxTokens\":8192,\"defaultTopP\":0.8,\"defaultFrequencyPenalty\":-0.2,\"defaultPresencePenalty\":0.3}");
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["defaultTemperature"] = 1.2);
        using var archive = new NativeArchive(file, Token);
        var result = await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
        Assert.Equal(new GenerationParameters(262144, .4, 8192, .8, -.2, .3), runtime.ReadGenerationDefaults());
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("without activation", StringComparison.Ordinal));
        runtime.Settings.Update(root => root["defaultTemperature"] = .6);
        string exported = Path.Combine(paths.Root, "export.agora");
        await runtime.ExportArchiveAsync(exported, new(false, false, false, true), Token);
        using var reopened = new NativeArchive(exported, Token);
        Assert.Equal(.6, reopened.ReadJson("settings.json").GetProperty("defaultTemperature").GetDouble());
        var cleared = Object("{\"version\":1,\"defaultTemperature\":1}");
        NativeSettingsArchive.Apply(cleared, Read("{}"), true, id => id);
        Assert.False(cleared.ContainsKey("defaultTemperature"));
    }

    [Theory]
    [InlineData(NativeImportStrategy.Merge)]
    [InlineData(NativeImportStrategy.Replace)]
    public async Task ExplicitCompactPromptImportOnNewInstallSurvivesRestart(NativeImportStrategy strategy)
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "compact.agora");
        WriteArchive(file, """{"contextCompactPrompt":"imported instructions"}""");
        using var archive = new NativeArchive(file, Token);
        await using (var runtime = new DesktopRuntime(paths))
            await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: strategy), Token);
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal("imported instructions", reopened.ReadContextOptions().Prompt);
    }

    [Fact]
    public async Task MissingActivePromptIsExplicitlyReportedAndDoesNotBindToAnUnrelatedPrompt()
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "missing-prompt.agora"); WriteArchive(file, "{\"activeSystemPromptId\":\"missing\"}");
        using var archive = new NativeArchive(file, Token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var result = await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
        Assert.Contains(result.Warnings, warning => warning.Contains("selection cleared: missing", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, runtime.Settings.Read().Element.GetProperty("activeSystemPromptId").ValueKind);
    }

    [Fact]
    public async Task SettingsOnlyRoundTripKeepsUnsafeSwitchIntentInertAndPreservesFontBytes()
    {
        var sourcePaths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(sourcePaths.Root);
        string archivePath = Path.Combine(sourcePaths.Root, "settings.agora");
        WriteArchive(archivePath, """
            {"contextTokenBudget":4096,"shellEnabled":true,"automationToolsEnabled":true,"fontPreference":"custom","customFontName":"Test font",
             "mcpServers":[{"id":"m","name":"Remote","url":"https://not-contacted.invalid","enabled":true,"headers":{"X-Key":"secret"}}],
             "customProviders":[{"id":"id","name":"Provider","protocol":"openai"}],"defaultTemperature":null}
            """, font: "synthetic-font");
        using var archive = new NativeArchive(archivePath, Token);
        var targetPaths = DesktopRuntimeTests.Paths();
        await using (var target = new DesktopRuntime(targetPaths))
        {
            Assert.Equal(8, target.PreviewArchive(archive, Token).Settings);
            var result = await target.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
            Assert.Equal(8, result.Settings); Assert.False(target.ShellEnabled); Assert.False(target.Settings.Read().Element.GetProperty("automationToolsEnabled").GetBoolean());
            Assert.Empty(target.McpConfigurations); Assert.Empty(target.ConchConfigurations);
            Assert.Equal(4096, target.Settings.Read().Element.GetProperty("contextTokenBudget").GetInt32());
            Assert.Contains(result.Warnings, warning => warning.Contains("not enabled", StringComparison.Ordinal));
            string exported = Path.Combine(targetPaths.Root, "roundtrip.agora");
            await target.ExportArchiveAsync(exported, new(false, false, false, true), Token);
            using var reopened = new NativeArchive(exported, Token);
            Assert.Equal(new[] { "settings" }, reopened.Categories); Assert.Empty(reopened.GraphEntries);
            var values = reopened.ReadJson("settings.json");
            Assert.True(values.GetProperty("shellEnabled").GetBoolean()); Assert.True(values.GetProperty("automationToolsEnabled").GetBoolean());
            Assert.DoesNotContain("secret", values.GetRawText()); Assert.Equal("custom", values.GetProperty("fontPreference").GetString());
            Assert.Equal("synthetic-font", reopened.ReadText("custom_font/font"));
        }
        await using var restarted = new DesktopRuntime(targetPaths);
        Assert.False(restarted.ShellEnabled); Assert.Empty(restarted.McpConfigurations); Assert.Empty(restarted.ConchConfigurations);
    }

    [Fact]
    public async Task SettingsAndPromptPublicationRollBackTogetherWhenConversationCommitFails()
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "all.agora");
        using (var source = NativeConversationArchiveTests.Seed(paths.Database))
            NativeConversationArchive.Export(source, file, Path.Combine(paths.Root, "work"), Token,
                portableEntries: new Dictionary<string, string> { ["settings.json"] = "{\"contextTokenBudget\":1234,\"activeSystemPromptId\":\"p\"}",
                    ["system_prompts.json"] = "[{\"id\":\"p\",\"title\":\"Imported\",\"content\":\"imported\"}]" });
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Settings.Update(root => { root["contextTokenBudget"] = 9000; root["systemPrompts"] = JsonNode.Parse("[{\"id\":\"p\",\"title\":\"Local\",\"content\":\"local\"}]"); });
        string before = target.Settings.Read().Json;
        using (var raw = SqliteStorageSchemaTests.Open(target.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER block_settings BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'injected'); END");
        var selection = new NativeImportSelection(NativeImportStrategy.Merge, SystemPrompts: NativeImportStrategy.Merge, Settings: NativeImportStrategy.Replace);
        await Assert.ThrowsAsync<SqliteException>(() => target.ImportArchiveAsync(archive, selection, Token));
        Assert.Equal(before, target.Settings.Read().Json); Assert.Empty(target.Store.ReadConversations());
        using (var raw = SqliteStorageSchemaTests.Open(target.Paths.Database)) SqliteStorageSchemaTests.Sql(raw, "DROP TRIGGER block_settings");
        await target.ImportArchiveAsync(archive, selection, Token);
        string importedId = target.ReadSystemPrompts().Single(prompt => prompt.Id != "p").Id;
        Assert.Equal(importedId, target.Settings.Read().Element.GetProperty("activeSystemPromptId").GetString());
    }

    [Fact]
    public async Task ExplicitDeviceEnableThenDisableOverridesThePreservedImportedExecutionIntent()
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        var store = new DesktopSettingsStore(paths);
        store.Update(root => NativeSettingsArchive.Apply(root, Read("{\"shellEnabled\":true,\"automationToolsEnabled\":true}"), false, id => id));
        Assert.True(NativeSettingsArchive.Capture(Object(store.Read().Json)).Values["shellEnabled"]!.GetValue<bool>());
        store.Update(root => { root["shellEnabled"] = true; root["automationToolsEnabled"] = true; });
        store.Update(root => { root["shellEnabled"] = false; root["automationToolsEnabled"] = false; });
        var captured = NativeSettingsArchive.Capture(Object(store.Read().Json)).Values;
        Assert.False(captured["shellEnabled"]!.GetValue<bool>()); Assert.False(captured["automationToolsEnabled"]!.GetValue<bool>());
        await using var runtime = new DesktopRuntime(paths);
        Assert.False(runtime.ShellEnabled);
    }

    [Fact]
    public async Task MissingFontFallsBackWithoutLosingOtherPortableFields()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root => { root["portableSettings"] = Object("{\"fontPreference\":\"custom\",\"customFontName\":\"Missing\",\"defaultTemperature\":null}");
            root["portableFontPath"] = Path.Combine(paths.Root, "portable-fonts", "missing.font"); });
        string file = Path.Combine(paths.Root, "no-font.agora");
        var result = await runtime.ExportArchiveAsync(file, new(false, false, false, true), Token);
        using var archive = new NativeArchive(file, Token);
        Assert.DoesNotContain("custom_font/font", archive.Names);
        Assert.Equal("app_default", archive.ReadJson("settings.json").GetProperty("fontPreference").GetString());
        Assert.False(archive.ReadJson("settings.json").TryGetProperty("customFontName", out _));
        Assert.Equal(JsonValueKind.Null, archive.ReadJson("settings.json").GetProperty("defaultTemperature").ValueKind);
        Assert.Contains(result.Warnings, warning => warning.StartsWith("Custom font unavailable", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"anthropicCacheTtl\":\"2h\"}")]
    [InlineData("{\"anthropicCacheEnabled\":\"true\"}")]
    [InlineData("{\"customProviders\":[{\"name\":\"x\",\"anthropicCacheTtl\":\"invalid\"}]}")]
    [InlineData("{\"defaultTemperature\":2.1}")]
    [InlineData("{\"defaultMaxTokens\":1.5}")]
    [InlineData("{\"defaultTopP\":2}")]
    [InlineData("{\"defaultFrequencyPenalty\":-3}")]
    [InlineData("{\"defaultPresencePenalty\":3}")]
    [InlineData("{\"contextCompactThresholdPercent\":49}")]
    [InlineData("{\"remoteEmbeddingModels\":[{\"id\":\"x\",\"type\":\"LOCAL\"}]}")]
    [InlineData("{\"mcpServers\":[{\"id\":\"x\",\"url\":{\"apiKey\":\"secret\"}}]}")]
    [InlineData("{\"contextTokenBudget\":1,\"contextTokenBudget\":2}")]
    public async Task InvalidSettingsRejectBeforeSelectedCategoryReplacement(string json)
    {
        var paths = DesktopRuntimeTests.Paths(); Directory.CreateDirectory(paths.Root);
        string file = Path.Combine(paths.Root, "invalid.agora"); WriteArchive(file, json);
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        target.Settings.Update(root => root["contextTokenBudget"] = 9000); string before = target.Settings.Read().Json;
        await Assert.ThrowsAsync<InvalidDataException>(() => target.ImportArchiveAsync(archive,
            new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Replace), Token));
        Assert.Equal(before, target.Settings.Read().Json);
    }

    private static void WriteArchive(string path, string settings, string? font = null)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Write(string name, string text) { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(text); }
        Write("manifest.json", "{\"agora_export_version\":6,\"categories\":[\"settings\"]}"); Write("settings.json", settings);
        if (font is not null) Write("custom_font/font", font);
    }
}
