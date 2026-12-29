using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed partial class ShellParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly OpenAiChatConfiguration Config = new(new Uri("https://example.invalid/v1/chat/completions"), "model");
    private static AgentToolRegistry Tools(DesktopRuntime runtime, bool confirm = false)
    {
        runtime.Settings.Update(root =>
        {
            root["shellEnabled"] = true;
            root["localShellEnabled"] = true;
            root["shellConfirmEnabled"] = confirm;
        });
        return runtime.BuildTools("c", Config, false);
    }

    private static Task<AgentToolResult> Run(AgentToolRegistry registry, string tool, object args) =>
        registry.ExecuteAsync(new ProviderToolCall("c1", "c1", tool, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);

    private static async Task<JsonNode> Success(AgentToolRegistry registry, string tool, object args)
    {
        var result = await Run(registry, tool, args);
        Assert.False(result.IsError, result.Content);
        return JsonNode.Parse(result.Content)!;
    }

    [Fact]
    public async Task LocalShellIsIndependentAndTrustCannotCrossADeviceReplacement()
    {
        using var fixture = new ConchFixture();
        using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(root => root["shellEnabled"] = true);
        Assert.True(runtime.ShellConfirmEnabled);
        Assert.False(runtime.LocalShellEnabled);
        Assert.DoesNotContain(runtime.BuildTools("c", Config, false).Entries, t => t.Name == "shell_exec");
        var server = new ConchServerConfiguration("dev", "Lab", new("http://127.0.0.1:1"), true);
        runtime.SaveConch(server, ConchFixture.Credential);
        var remote = runtime.BuildTools("c", Config, false);
        Assert.Equal("Lab", (await Success(remote, "shell_list", new { }))["devices"]![0]!["name"]!.GetValue<string>());
        var both = Tools(runtime, true);
        Assert.True((await Run(both, "file_read", new { path = "/sample" })).IsError);
        var request = Run(both, "file_multi_edit", new { server = "lab", path = "/sample",
            edits = new[] { new { old_string = "alpha", new_string = "beta" } } });
        var prompt = Assert.IsType<ShellConfirmation>(runtime.ShellConfirmation.Pending);
        Assert.Contains("- alpha", prompt.Summary);
        Assert.Contains("+ beta", prompt.Summary);
        runtime.SaveConch(server with { Endpoint = new("http://127.0.0.1:2") }, ConchFixture.Credential);
        Assert.True(runtime.ShellConfirmation.Resolve(prompt.Id, true, true));
        Assert.True((await request).IsError);
        var next = Run(Tools(runtime, true), "file_write", new { server = "Lab", path = "/sample", content = "update" });
        var second = Assert.IsType<ShellConfirmation>(runtime.ShellConfirmation.Pending);
        Assert.True(runtime.ShellConfirmation.Resolve(second.Id, false));
        Assert.True((await next).IsError);
        Assert.Empty(fixture.Paths);
    }

    [Fact]
    public async Task ListSwitchRevokesBothProtocolsEvenInExistingToolsAndPendingConfirmations()
    {
        var paths = DesktopRuntimeTests.Paths();
        using var fixture = new ConchFixture();
        using var http = new HttpClient(fixture);
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            var conch = new ConchServerConfiguration("a", "Lab", new("http://127.0.0.1:1"), true);
            var ssh = new SshServerConfiguration("b", "SSH", "example.invalid", 22, "tester", "SHA256:example", true);
            runtime.SaveConch(conch, ConchFixture.Credential);
            runtime.SaveSsh(ssh, "example-password");
            var prior = Tools(runtime, true);
            Assert.Equal(3, (await Success(prior, "shell_list", new { }))["devices"]!.AsArray().Count);
            var pending = Run(prior, "shell_exec", new { server = "Lab", command = "echo probe", timeout_ms = 1000 });
            var prompt = Assert.IsType<ShellConfirmation>(runtime.ShellConfirmation.Pending);
            runtime.SaveConch(conch with { Enabled = false });
            runtime.SaveSsh(ssh with { Enabled = false });
            Assert.True(runtime.ShellConfirmation.Resolve(prompt.Id, true));
            Assert.True((await pending).IsError);
            foreach (var tools in new[] { prior, Tools(runtime) })
            {
                Assert.Single((await Success(tools, "shell_list", new { }))["devices"]!.AsArray());
                foreach (var name in new[] { "lab", "ssh" })
                    Assert.True((await Run(tools, "file_read", new { server = name, path = "/sample" })).IsError);
                Assert.True((await Run(tools, "file_transfer", new {
                    source_server = "Lab", source_path = "/sample", destination_server = "Lab", destination_path = "/copy"
                })).IsError);
            }
            runtime.SaveConch(conch);
            runtime.SaveSsh(ssh);
            Assert.Equal(3, (await Success(Tools(runtime), "shell_list", new { }))["devices"]!.AsArray().Count);
            runtime.SaveConch(conch with { Enabled = false });
            runtime.SaveSsh(ssh with { Enabled = false });
            Assert.Empty(fixture.Paths);
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.False(Assert.Single(reopened.ConchConfigurations).Enabled);
        Assert.False(Assert.Single(reopened.SshConfigurations).Enabled);
    }

    [Fact]
    public async Task StaleRegistryCannotUseLocalFilesAfterRevocation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime, true);
        string path = Path.Combine(runtime.Paths.Root, "refused.txt");
        var pending = Run(tools, "file_write", new { path, content = "text" });
        var prompt = Assert.IsType<ShellConfirmation>(runtime.ShellConfirmation.Pending);
        runtime.Settings.Update(root => root["localShellEnabled"] = false);
        runtime.ShellConfirmation.Resolve(prompt.Id, true);
        Assert.True((await pending).IsError);
        Assert.False(File.Exists(path));
        var enabled = Tools(runtime);
        await runtime.SetChatToolGroupAsync("c", "terminal", false);
        Assert.True((await Run(enabled, "file_write", new { path, content = "text" })).IsError);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task LinuxShellPreservesExecuteBitsAndNeverStagesWorldReadableData()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        string path = Path.Combine(runtime.Paths.Root, "sample:script");
        await Success(tools, "file_write", new { path, content = "#!/bin/sh\nexit 1" });
        var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(privateMode, File.GetUnixFileMode(path));
        var executable = privateMode | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(path, executable | UnixFileMode.SetUser);
        await Success(tools, "file_write", new { path, content = "#!/bin/sh\nexit 0" });
        Assert.Equal(executable, File.GetUnixFileMode(path));
        Assert.Equal("#!/bin/sh\nexit 0", File.ReadAllText(path));
        var stage = path + ".staging";
        using var output = ExecutionPlatform.Current.CreateStage(stage);
        Assert.Equal(privateMode, File.GetUnixFileMode(stage));
    }

    [Fact]
    public void LinuxCrashMetadataOnlyReadsCpuNameCountAndRam()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var cpu = Path.Combine(folder.FullName, "cpu");
            var ram = Path.Combine(folder.FullName, "mem");
            File.WriteAllText(cpu, "processor : 0\nmodel name : Sample CPU\nSerial : private\nprocessor : 1\n");
            File.WriteAllText(ram, "MemTotal:  4096 kB\n");
            Assert.Equal(new DesktopCrashHardware("Sample CPU", 2, 4194304), LinuxExecutionPlatform.ReadHardware(cpu, ram));
            File.Delete(cpu);
            File.WriteAllText(ram, "MemTotal: 9223372036854775807 kB\n");
            Assert.Equal(default, LinuxExecutionPlatform.ReadHardware(cpu, ram));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task MultiEditIsOrderedAtomicAndProtectsLineEndingsAndDigests()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        string path = Path.Combine(runtime.Paths.Root, "sample.txt");
        const string original = "a\r\nb\r\nc\r\n";
        var write = await Success(tools, "file_write", new { path, content = original });
        string hash = write["sha256"]!.GetValue<string>();
        Assert.True((await Run(tools, "file_write", new { path, content = "", expected_sha256 = new string('0', 64) })).IsError);
        object Edit(string last) => new { path, expected_sha256 = hash,
            edits = new[] { new { old_string = "a\nb", new_string = "A\nB" }, new { old_string = last, new_string = "C" } } };
        Assert.True((await Run(tools, "file_multi_edit", Edit("missing"))).IsError);
        Assert.Equal(original, await File.ReadAllTextAsync(path, Token));
        var edit = await Success(tools, "file_multi_edit", Edit("A"));
        Assert.Equal(2, edit["replacements"]!.GetValue<int>());
        Assert.Equal("C\r\nB\r\nc\r\n", await File.ReadAllTextAsync(path, Token));
        Assert.True((await Run(tools, "file_edit", new { path, old_string = "B", new_string = "", expected_sha256 = hash })).IsError);
        Assert.Single(Directory.GetFiles(runtime.Paths.Root, "*.txt"));
        Assert.Empty(Directory.GetFiles(runtime.Paths.Root, "*.tmp"));
    }

    [Fact]
    public async Task FilePagesGlobAndContextGrepUseByteAndLineCoordinates()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        string root = Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "tree")).FullName;
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "nested")).FullName, "sample.txt");
        await File.WriteAllTextAsync(path, "一\r\nTwo\r\n三\r\n", Token);
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.Copy(path, Path.Combine(root, ".git", "hidden.txt"));
        var bytes = await Success(tools, "file_read", new { path, offset = 5, limit = 3 });
        Assert.Equal("Two", bytes["content"]!.GetValue<string>());
        Assert.Equal(8L, bytes["next_offset"]!.GetValue<long>());
        var lines = await Success(tools, "file_read", new { path, start_line = 2, max_lines = 1 });
        Assert.Equal("     2\tTwo", lines["content"]!.GetValue<string>());
        Assert.Equal(10L, lines["next_offset"]!.GetValue<long>());
        Assert.Single((await Success(tools, "file_glob", new { path = root, pattern = "**/*.txt" }))["files"]!.AsArray());
        Assert.Empty((await Success(tools, "file_glob", new { path = root, pattern = "*.txt", depth = 1 }))["files"]!.AsArray());
        var grep = await Success(tools, "file_grep", new { path = root, pattern = "two", case_insensitive = true, context = 1 });
        var match = Assert.Single(grep["matches"]!.AsArray())!;
        Assert.Equal("一", match["before"]![0]!.GetValue<string>());
        Assert.Equal("三", match["after"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task LocalCopiesVerifyDigestAndExposeImagesOnlyAsMedia()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        byte[] bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/aLoAAAAASUVORK5CYII=");
        string path = Path.Combine(runtime.Paths.Root, "tiny.png");
        string to = path + ".copy";
        await File.WriteAllBytesAsync(path, bytes, Token);
        object Copy(string dest, bool overwrite = false) => new { source_server = LocalShellTools.ServerName,
            destination_server = LocalShellTools.ServerName, source_path = path, destination_path = dest, overwrite };
        var receipt = await Success(tools, "file_transfer", Copy(to));
        Assert.Equal(ShellFiles.Hash(bytes), receipt["destination_sha256"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(to, Token));
        Assert.True((await Run(tools, "file_transfer", Copy(to))).IsError);
        Assert.Equal("unchanged", (await Success(tools, "file_transfer", Copy(path)))["status"]!.GetValue<string>());
        await Success(tools, "file_transfer", Copy(to, true));
        var image = await Run(tools, "file_view_image", new { path });
        Assert.False(image.IsError);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), image.Content);
        Assert.Equal(bytes, Assert.Single(image.Images!).Bytes);
    }

    [Fact]
    public async Task RemoteRelayReconcilesLostChunkReceiptWithoutReplay()
    {
        byte[] bytes = new byte[262150];
        Random.Shared.NextBytes(bytes);
        string sha = ShellFiles.Hash(bytes);
        using var buffer = new MemoryStream();
        object Respond(string path, JsonElement data)
        {
            if (path.EndsWith("capabilities")) return new { chunk_bytes = 262144, max_bytes = 1073741824 };
            string id = data.GetProperty("id").GetString()!;
            if (path.EndsWith("begin")) return new { id, state = "writing" };
            if (path.EndsWith("chunk"))
            {
                buffer.Write(data.GetProperty("data").GetBytesFromBase64());
                if (buffer.Length == 262144) throw new HttpRequestException("lost reply");
                return new { offset = buffer.Length };
            }
            if (path.EndsWith("status")) return new { id, state = "writing", offset = buffer.Length };
            return new { id, path = "/dest", state = "committed", size = bytes.Length, sha256 = sha };
        }
        using var fixture = new ConchFixture { Respond = Respond };
        using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.SaveConch(new("dev", "Lab", new("http://127.0.0.1:1"), true), ConchFixture.Credential);
        string local = Path.Combine(runtime.Paths.Root, "test.bin");
        await File.WriteAllBytesAsync(local, bytes, Token);
        await Success(Tools(runtime), "file_transfer", new { source_server = LocalShellTools.ServerName,
            source_path = local, destination_server = "Lab", destination_path = "/dest" });
        Assert.Equal(bytes, buffer.ToArray());
        Assert.Equal(2, fixture.Paths.Count(path => path.EndsWith("chunk")));
        Assert.Contains("/file/transfer/status", fixture.Paths);
    }

    [Fact]
    public async Task ChangingDeviceProtocolRequiresNewSessionAndCommitsBothCollectionsTogether()
    {
        var paths = DesktopRuntimeTests.Paths();
        var ssh = new SshServerConfiguration("a", "Remote", "example.invalid", 22, "tester", "SHA256:example", true);
        var conch = new ConchServerConfiguration("a", "Remote", new("http://127.0.0.1:1"), true);
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveConch(conch, ConchFixture.Credential);
            Assert.Throws<ArgumentException>(() => runtime.SaveSsh(ssh, "example-password"));
            Assert.Throws<ArgumentException>(() => runtime.SaveSsh(ssh, replaceProtocol: true));
            Assert.Throws<ArgumentException>(() => runtime.SaveSsh(ssh with { HostKey = "" }, "example-password", replaceProtocol: true));
            Assert.True(runtime.HasConchSession("a"));
            runtime.SaveSsh(ssh, privateKey: "example-private-key", replaceProtocol: true);
            Assert.True(runtime.UsesSshPrivateKey("a"));
            Assert.Empty(runtime.ConchConfigurations);
            Assert.False(runtime.HasConchSession("a"));
        }
        await using (var reopened = new DesktopRuntime(paths))
        {
            Assert.Empty(reopened.ConchConfigurations);
            Assert.Equal(ssh, Assert.Single(reopened.SshConfigurations));
            Assert.True(reopened.UsesSshPrivateKey("a"));
            Assert.Throws<ArgumentException>(() => reopened.SaveConch(conch, replaceProtocol: true));
            Assert.Equal(ssh, Assert.Single(reopened.SshConfigurations));
            reopened.SaveConch(conch, ConchFixture.Credential, replaceProtocol: true);
            Assert.Empty(reopened.SshConfigurations);
        }
        await using var final = new DesktopRuntime(paths);
        Assert.Empty(final.SshConfigurations);
        Assert.Equal(conch, Assert.Single(final.ConchConfigurations));
        Assert.True(final.HasConchSession("a"));
    }

    [Fact]
    public async Task SshRestoresProtectedPasswordAndNeverOffersDurableJobs()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Settings.Update(root => root["shellEnabled"] = true);
            var server = new SshServerConfiguration("a", "Remote", "example.invalid", 22, "tester", "SHA256:fake", true);
            runtime.SaveSsh(server, "example-password");
            Assert.True(runtime.HasSshSession("a"));
            Assert.DoesNotContain("example-password", await File.ReadAllTextAsync(paths.Settings, Token));
            var tools = runtime.BuildTools("c", Config, false);
            Assert.Contains(tools.Entries, t => t.Name == "shell_exec");
            Assert.DoesNotContain(tools.Entries, t => t.Name.StartsWith("shell_job_") || t.Name == "file_view_image");
            Assert.True((await Run(tools, "file_transfer", new { source_server = "Remote", source_path = "/a",
                destination_server = "Remote", destination_path = "/b" })).IsError);
            Assert.Throws<ArgumentException>(() => runtime.SaveSsh(server with { Host = "another.invalid" }));
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Single(reopened.SshConfigurations);
        Assert.True(reopened.HasSshSession("a"));
        Assert.Equal("example-password", reopened.ShellDevices.BeginEdit(reopened.ShellDevices.Read().Single()).ReadCredential());
        var resumed = reopened.BuildTools("c", Config, false);
        Assert.Contains(resumed.Entries, t => t.Name == "shell_exec");
        Assert.DoesNotContain(resumed.Entries, t => t.Name.StartsWith("shell_job_"));
    }

    [Fact]
    public void ModelSeesPlainShellTextWithSelectionAndSearchContextButOtherToolsStayOpaque()
    {
        var raw = JsonSerializer.Serialize(new { command = "print", state = "succeeded", output = "first\nmiddle\nlast\n" });
        string args = """{"head_lines":1,"tail_lines":1}""";
        var text = ShellToolText.Render("shell_exec", args, raw);
        Assert.Contains("output_omitted_lines: 1", text);
        Assert.Contains("first\n... (1 lines omitted) ...\nlast", text);
        Assert.DoesNotContain("print", text);
        Assert.Equal(raw, ShellToolText.Render("mcp_call_tool", args, raw));
        Assert.Equal(raw, ShellToolText.Render("shell_list", args, raw));
        var grep = ShellToolText.Render("file_grep", """{"path":"/work"}""",
            """{"matches":[{"path":"/work/f.txt","line":2,"content":"hit","before":["head"],"after":["tail"]}]}""");
        Assert.Equal("root: /work\n\nf.txt-1-head\nf.txt:2:hit\nf.txt-3-tail", grep);
    }

    [Fact]
    public async Task ExplicitBackgroundJobHasItsOwnDeadlineAndDoesNotRestartOnWait()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        var started = await Success(tools, "shell_exec", new { command = OperatingSystem.IsLinux() ? "sleep 30" : "Start-Sleep -Seconds 30", timeout_ms = 1000,
            workdir = runtime.Paths.Root, background = true, description = "Synthetic timeout" });
        string id = started["job_id"]!.GetValue<string>();
        var waited = await Success(tools, "shell_job_wait", new { job_id = id, timeout_ms = 20000 });
        Assert.Equal("timed_out", waited["state"]!.GetValue<string>());
        var list = await Success(tools, "shell_job_list", new { limit = 0 });
        Assert.Equal(id, Assert.Single(list["jobs"]!.AsArray())!["job_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task DirectConchToConchDelegatesOneReadWithoutExposingApiKeysOrContents()
    {
        const string path = "/source.bin";
        string hash = ShellFiles.Hash([1, 2, 3]);
        string? delegated = null;
        object Respond(string route, JsonElement args)
        {
            if (route.EndsWith("capabilities")) return new { chunk_bytes = 262144, max_bytes = 1073741824, direct = true };
            if (route.EndsWith("info")) return new { path, size = 3, sha256 = hash };
            if (route.EndsWith("probe")) return new { direct = true };
            string id = args.GetProperty("id").GetString()!;
            if (route.EndsWith("begin")) return new { id, state = "writing" };
            if (route.EndsWith("pull"))
            {
                delegated = args.GetProperty("peer").GetRawText();
                return new { offset = 3 };
            }
            return new { id, path = "/dest", state = "committed", size = 3, sha256 = hash };
        }
        using var fixture = new ConchFixture { Respond = Respond };
        using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.SaveConch(new("dev", "Lab", new("http://127.0.0.1:1"), true), ConchFixture.Credential);
        runtime.SaveConch(new("dev2", "Lab2", new("http://127.0.0.1:2"), true), ConchFixture.Credential);
        var receipt = await Success(Tools(runtime), "file_transfer", new { source_server = "Lab",
            source_path = path, destination_server = "Lab2", destination_path = "/dest" });
        Assert.True(receipt["direct"]!.GetValue<bool>());
        Assert.NotNull(delegated);
        Assert.DoesNotContain(ConchFixture.Credential, delegated);
        Assert.DoesNotContain(path, delegated);
        using var peer = JsonDocument.Parse(delegated);
        var session = peer.RootElement.GetProperty("session").GetBytesFromBase64();
        using var read = JsonDocument.Parse(ConchCrypto.Decrypt(session, peer.RootElement.GetProperty("body").GetString()!));
        Assert.Equal(path, read.RootElement.GetProperty("path").GetString());
        Assert.DoesNotContain("/file/transfer/read", fixture.Paths);
        Assert.DoesNotContain("/file/transfer/chunk", fixture.Paths);
    }

    [Fact]
    public async Task ShellProgressAndFileCopyPercentArriveBeforeCompletion()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        var command = new ProviderToolCall("c1", "c1", "shell_exec", JsonSerializer.Serialize(new
        {
            command = OperatingSystem.IsLinux() ? "echo one; sleep 1.1; echo two" : "Write-Output 'one'; Start-Sleep -Milliseconds 1100; Write-Output 'two'",
            workdir = runtime.Paths.Root, timeout_ms = 15000
        }), JsonSerializer.SerializeToElement(new { }));
        var previews = new List<string>();
        var final = await tools.ExecuteAsync(command, Token, null, (text, _, _) =>
        {
            if (text is not null) previews.Add(text);
            return Task.CompletedTask;
        });
        Assert.Contains(previews, text => text.Contains("one") && !text.Contains("two"));
        Assert.Contains("two", final.Content);
        var path = Path.Combine(runtime.Paths.Root, "sample.bin");
        await File.WriteAllBytesAsync(path, new byte[524288], Token);
        var transfer = new ProviderToolCall("t1", "t1", "file_transfer", JsonSerializer.Serialize(new
        {
            source_server = LocalShellTools.ServerName, source_path = path,
            destination_server = LocalShellTools.ServerName, destination_path = path + ".copy"
        }), JsonSerializer.SerializeToElement(new { }));
        var reports = new List<int>();
        var copied = await tools.ExecuteAsync(transfer, Token, null, (_, percent, _) =>
        {
            if (percent is not null) reports.Add(percent.Value);
            return Task.CompletedTask;
        });
        Assert.False(copied.IsError);
        Assert.Equal(new[] { 0, 25, 50, 74, 99 }, reports);
    }

    [Fact]
    public async Task ShellTargetResolvesBeforeCompletionWithoutServerArgument()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        var command = new ProviderToolCall("c1", "c1", "shell_exec", JsonSerializer.Serialize(new
        {
            command = "Write-Output 'target'",
            workdir = runtime.Paths.Root, timeout_ms = 15000
        }), JsonSerializer.SerializeToElement(new { }));
        var targets = new List<string>();
        var final = await tools.ExecuteAsync(command, Token, null, (_, _, target) =>
        {
            if (target is not null) targets.Add(target);
            return Task.CompletedTask;
        });
        Assert.False(final.IsError, final.Content);
        Assert.Equal(new[] { LocalShellTools.ServerName }, targets);
    }

    [Fact]
    public async Task OversizedMultibytePagesPreserveJsonAndRoundTripWithoutSplittingRunes()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var tools = Tools(runtime);
        string path = Path.Combine(runtime.Paths.Root, "pages.txt");
        string original = string.Concat(Enumerable.Repeat("文🌊\n", 16000));
        await File.WriteAllTextAsync(path, original, Token);
        var content = new StringBuilder();
        long offset = 0;
        for (int page = 0; page < 10; page++)
        {
            var result = await Run(tools, "file_read", new { path, offset });
            Assert.False(result.IsError, result.Content);
            Assert.True(result.Content.Length < 100000);
            using var json = JsonDocument.Parse(result.Content);
            content.Append(json.RootElement.GetProperty("content").GetString());
            if (!json.RootElement.GetProperty("truncated").GetBoolean()) break;
            long next = json.RootElement.GetProperty("next_offset").GetInt64();
            Assert.True(next > offset);
            offset = next;
        }
        Assert.Equal(original, content.ToString());
    }
}
