using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ArchiveSettingsIsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(NativeImportStrategy.Merge)]
    [InlineData(NativeImportStrategy.Replace)]
    public async Task ImportedDevicesWithReusedIdsNeverAcquireLocalSecrets(NativeImportStrategy strategy)
    {
        var paths = DesktopRuntimeTests.Paths();
        var network = new UnexpectedRequests();
        using var http = new HttpClient(network);
        await using var runtime = new DesktopRuntime(paths, http);
        runtime.SaveConch(new("remote", "Conch", new("https://local.invalid/")), "private-conch");
        runtime.SaveSsh(new("ssh", "SSH", "local.invalid", 22, "local", "SHA256:fixture"), "private-ssh");
        await runtime.SaveMcpAsync(new("mcp", "MCP", new Uri("https://local.invalid/mcp"),
            headers: new Dictionary<string, string> { ["X-Fixture"] = "private-mcp" }), Token);
        runtime.Settings.Update(root => root["futurePreference"] = new JsonObject { ["nested"] = 42 });
        var before = runtime.Settings.Read().Element;
        using var archive = Open(paths.Root, 6, """
            {"shellDevices":[{"id":"remote","name":"Conch","type":"conch","serverUrl":"https://import.invalid/","apiKey":"hidden"},
                             {"id":"ssh","name":"SSH","type":"ssh","sshHost":"import.invalid","sshPort":2222,"sshUser":"changed","sshPassword":"hidden"}],
             "mcpServers":[{"id":"mcp","name":"MCP","transport":"sse","url":"https://import.invalid/mcp","enabled":true,"headers":{"X-Fixture":"hidden"}}],
             "sshServers":[{"id":"ssh","host":"import.invalid"}],"conchServers":[{"id":"remote","endpoint":"https://import.invalid/"}],
             "desktopBackup":{"Enabled":true},"futurePreference":0}
            """);
        var result = await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: strategy), Token);
        Assert.Contains(result.Warnings, warning => warning.Contains("API Keys", StringComparison.Ordinal));
        var after = runtime.Settings.Read().Element;
        foreach (var key in new[] { "conchServers", "sshServers", "mcpServers", "futurePreference" })
            Assert.True(JsonElement.DeepEquals(before.GetProperty(key), after.GetProperty(key)));
        Assert.False(runtime.ReadBackupOptions().Enabled);
        Assert.DoesNotContain("hidden", after.GetRawText());
        foreach (var item in runtime.ShellDevices.Read())
        {
            var edit = runtime.ShellDevices.BeginEdit(item);
            Assert.Equal(item.Id == "ssh" ? "private-ssh" : "private-conch", edit.ReadCredential());
        }
        Assert.Equal(2, runtime.ShellDevices.Read().Count);
        var server = Assert.Single(runtime.McpConfigurations);
        Assert.Equal("local.invalid", server.Endpoint!.Host);
        Assert.Equal("private-mcp", server.Headers["X-Fixture"]);
        var output = Path.Combine(paths.Root, "roundtrip.agora");
        await runtime.ExportArchiveAsync(output, new(false, false, false, true), Token);
        using var exported = new NativeArchive(output, Token);
        Assert.DoesNotContain("api_keys", exported.Categories);
        var portable = exported.ReadText("settings.json");
        Assert.Contains("import.invalid", portable);
        Assert.DoesNotContain("local.invalid", portable);
        Assert.DoesNotContain("private-", portable);
        Assert.DoesNotContain("hidden", portable);
        Assert.Equal(0, network.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task KeysAreUnsupportedEvenWithNoDeviceTableAndSkippedSettingsStayUnchanged(int version)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SetProviderKey("OpenAI", "private-provider");
        var before = runtime.Settings.Read();
        using var archive = Open(runtime.Paths.Root, version, version == 1 ? null : "malformed skipped document");
        var result = await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip), Token);
        Assert.Contains(result.Warnings, warning => warning.Contains("API Keys", StringComparison.Ordinal));
        Assert.Same(before, runtime.Settings.Read());
        Assert.Equal("private-provider", runtime.GetProviderKey("OpenAI"));
    }

    [Fact]
    public async Task SettingsOnlyImportDoesNotValidateAnUnselectedLocalPromptCatalog()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["systemPrompts"] = JsonNode.Parse("""[{"futureFormat":true}]"""));
        using var archive = Open(runtime.Paths.Root, 6, """{"contextTokenBudget":1234}""");
        await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
        var settings = runtime.Settings.Read().Element;
        Assert.Equal(1234, settings.GetProperty("contextTokenBudget").GetInt32());
        Assert.True(settings.GetProperty("systemPrompts")[0].GetProperty("futureFormat").GetBoolean());
    }

    [Theory]
    [InlineData("speechRecognitionConfigs")]
    [InlineData("textToSpeechConfigs")]
    public async Task MergingAVoiceProfileLeavesUnrelatedLocalExtensionsAndNewTypesInPlace(string key)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root[key] = JsonNode.Parse("""
            [{"id":"a","name":"Local","type":"SYSTEM","future":{"n":3}},
             {"id":"b","name":"Future","type":"FUTURE","future":{"n":4}}]
            """));
        using var archive = Open(runtime.Paths.Root, 6, """
            {"KEY":[{"id":"c","name":"Imported","type":"SYSTEM","foreign":"excluded"}]}
            """.Replace("KEY", key, StringComparison.Ordinal));
        await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
        var rows = runtime.Settings.Read().Element.GetProperty(key);
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal(3, rows[0].GetProperty("future").GetProperty("n").GetInt32());
        Assert.Equal(4, rows[1].GetProperty("future").GetProperty("n").GetInt32());
        Assert.Equal("c", rows[2].GetProperty("id").GetString());
        Assert.False(rows[2].TryGetProperty("foreign", out _));
        var output = Path.Combine(runtime.Paths.Root, "portable.agora");
        await runtime.ExportArchiveAsync(output, new(false, false, false, true), Token);
        using var exported = new NativeArchive(output, Token);
        var portable = exported.ReadText("settings.json");
        Assert.DoesNotContain("future", portable);
        Assert.DoesNotContain("FUTURE", portable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergedVoiceExtensionsStayWithTheOriginalEndpoint(bool replaceEndpoint)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var profile = new VoiceProfile("voice", "Local", "CLOUD", BaseUrl: "https://local.invalid/v1", Model: "fixture");
        runtime.SaveVoice(false, profile, "local-voice-key");
        runtime.Settings.Update(root => root["speechRecognitionConfigs"]![0]!["future"] = "local-only");
        var address = replaceEndpoint ? "https://import.invalid/v1" : profile.BaseUrl;
        using var archive = Open(runtime.Paths.Root, 6, """
            {"speechRecognitionEnabled":true,"speechRecognitionConfigs":[{"id":"voice","name":"Imported",
                "type":"CLOUD","protocol":"openai","baseUrl":"ADDRESS","model":"fixture","future":"discard"}]}
            """.Replace("ADDRESS", address, StringComparison.Ordinal));
        await runtime.ImportArchiveAsync(archive, new(NativeImportStrategy.Skip, Settings: NativeImportStrategy.Merge), Token);
        var voice = runtime.ReadVoice(false);
        Assert.False(voice.Enabled);
        var applied = Assert.Single(voice.Profiles);
        Assert.Equal("Imported", applied.Name);
        Assert.Equal(address, applied.BaseUrl);
        Assert.Equal(!replaceEndpoint, runtime.HasVoiceKey(false, applied));
        var row = runtime.Settings.Read().Element.GetProperty("speechRecognitionConfigs")[0];
        Assert.Equal(!replaceEndpoint, row.TryGetProperty("future", out var extension));
        if (!replaceEndpoint) Assert.Equal("local-only", extension.GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedConversationCannotOverwritePromptsChangedBeforePublication(bool replace)
    {
        var sourcePath = SqliteStorageSchemaTests.DatabasePath();
        using var source = NativeConversationArchiveTests.Seed(sourcePath);
        var path = sourcePath + ".agora";
        NativeConversationArchive.Export(source, path, sourcePath + ".work", Token);
        using var archive = new NativeArchive(path, Token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var existing = JsonNode.Parse("""[{"id":"p","title":"Local","content":"original"}]""")!.AsArray();
        var incoming = JsonNode.Parse("""[{"id":"p","title":"Imported","content":"archive"}]""")!.AsArray();
        runtime.Settings.Update(root => root["systemPrompts"] = existing.DeepClone());
        var plan = NativePromptArchive.Plan(existing, incoming, replace);
        Assert.Throws<InvalidOperationException>(() => NativeConversationArchive.Import(runtime.Store, archive, false,
            Path.Combine(runtime.Paths.Root, "staging"), Token, resolvePromptId: plan.Resolve, beforeCommit: () =>
            {
                // The graph has already been staged with the original ID mapping.
                runtime.Settings.Update(root => root["systemPrompts"]![0]!["content"] = "concurrent edit");
                runtime.Settings.Update(plan.Publish);
            }));
        Assert.Equal("concurrent edit", Assert.Single(runtime.ReadSystemPrompts()).Content);
        Assert.Empty(runtime.Store.ReadConversations());
    }

    private static NativeArchive Open(string root, int version, string? settings)
    {
        string path = Path.Combine(root, "fixture.agora");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string file, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file).Open());
                writer.Write(text);
            }
            string[] categories = settings == null ? ["api_keys"] : ["settings", "api_keys"];
            Add("manifest.json", JsonSerializer.Serialize(new { agora_export_version = version, categories }));
            if (settings != null) Add("settings.json", settings);
            Add("api_keys.json", """{"OpenAI":"hidden","ssh":"hidden","remote":"hidden","mcp":"hidden"}""");
        }
        return new(path, Token);
    }

    private sealed class UnexpectedRequests : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("Unexpected network operation");
        }
    }
}
