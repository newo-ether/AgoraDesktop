using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class InstructionLinkTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DesktopDataPaths LinkedHome()
    {
        var root = DesktopRuntimeTests.Paths().Root;
        Directory.CreateDirectory(Path.Combine(root, "var", "home"));
        Directory.CreateSymbolicLink(Path.Combine(root, "home"), Path.Combine(root, "var", "home"));
        return new(Path.Combine(root, "home", "user", ".local", "share", "AgoraDesktop"));
    }

    [Fact]
    public async Task HomeAliasWorksForAllInstructionStoresAndFirstSend()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux data-directory aliases only.");
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var paths = LinkedHome();
        var library = new PromptLibrary(paths.Root, (_, fallback) => fallback);
        library.Memories.Create("note", "memory", "saved");
        library.Skills.Create("note", "skill", "saved");
        Assert.Equal("memory", library.Memories.Read("note"));
        Assert.Equal("skill", library.Skills.Read("note"));
        await using var runtime = new DesktopRuntime(paths);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model",
            systemPrompt: _ => ValueTask.FromResult<string?>("before {active_memory} after"));
        foreach (string chat in new[] { "first", "saved" })
        {
            var run = await runtime.SendAsync(chat, "hello", config, token: Token);
            Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
            var request = await server.NextRequestAsync(Token);
            if (chat == "saved") Assert.Contains("before present after", request.Body);
            else
            {
                runtime.ActiveMemory.Create("active_memory", "present");
            }
        }
    }

    [Theory]
    [InlineData("app")]
    [InlineData("skill_db")]
    [InlineData("skill_meta.json")]
    [InlineData("note.md")]
    [InlineData("dangling.md")]
    public void StoreBoundariesAndFilesStillRejectLinks(string entry)
    {
        var root = DesktopRuntimeTests.Paths().Root;
        var target = Directory.CreateDirectory(DesktopRuntimeTests.Paths().Root).FullName;
        var store = Path.Combine(root, "skills", "skill_db");
        var library = new PromptLibrary(root, (_, fallback) => fallback);
        if (entry is "app" or "skill_db")
        {
            string path = entry == "app" ? root : store;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Directory.CreateSymbolicLink(path, target);
            Assert.Throws<IOException>(() => library.Skills.Create("other", "blocked"));
        }
        else
        {
            Directory.CreateDirectory(store);
            if (entry != "dangling.md") File.WriteAllText(Path.Combine(target, entry), "{}");
            File.CreateSymbolicLink(Path.Combine(store, entry), Path.Combine(target, entry));
            Assert.Throws<IOException>(() => library.Skills.List());
        }
        Assert.False(File.Exists(Path.Combine(target, "other.md")));
    }

    [Fact]
    public void RechecksDirectoryAfterReadingThroughHomeAlias()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux data-directory aliases only.");
        var paths = LinkedHome();
        var store = new PromptLibrary(paths.Root, (_, fallback) => fallback).Skills;
        store.Create("note", "original", "private");
        var before = store.ReadFile("note");
        string directory = Path.Combine(paths.Root, "skills");
        string outside = DesktopRuntimeTests.Paths().Root;
        Directory.Move(directory, outside);
        Directory.CreateSymbolicLink(directory, outside);
        Assert.Throws<IOException>(() => store.Read("note"));
        Assert.Throws<IOException>(() => store.Capture());
        Assert.Throws<IOException>(() => store.Save(before, new("renamed", "replacement")));
        Assert.Throws<IOException>(() => store.Import([], replace: true));
        File.Delete(directory);
        Directory.Move(outside, directory);
        Assert.Equal(before, Assert.Single(store.Capture()));
    }

    [Fact]
    public async Task InvalidUtf8FailsLocallyWithoutContactingProvider()
    {
        await using var server = new LoopbackProviderServer((_, _) => Task.CompletedTask);
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var directory = Directory.CreateDirectory(Path.Combine(paths.Root, "memories"));
        File.WriteAllBytes(Path.Combine(directory.FullName, "active_memory.md"), [0x80]);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model",
            systemPrompt: _ => ValueTask.FromResult<string?>("{active_memory}"));
        var run = await runtime.SendAsync("local", "hello", config, token: Token);
        Assert.Equal(RunStatus.Failed, (await run!.Completion.WaitAsync(Token)).Status);
        Assert.Equal(0, server.RequestCount);
        var payload = runtime.Store.ReadSnapshot("local")!.Messages.Single(m => m.Role == StoredMessageRole.Model).Payload;
        Assert.Equal("instruction_storage", payload.Element.GetProperty("errorCode").GetString());
        Assert.DoesNotContain(paths.Root, payload.Json);
    }

    [Fact]
    public async Task InternalDirectoryLinkFailsLocallyWithoutContactingProvider()
    {
        await using var server = new LoopbackProviderServer((_, _) => Task.CompletedTask);
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var outside = Directory.CreateDirectory(DesktopRuntimeTests.Paths().Root);
        Directory.CreateSymbolicLink(Path.Combine(paths.Root, "memories"), outside.FullName);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model",
            systemPrompt: _ => ValueTask.FromResult<string?>("{active_memory}"));
        var run = await runtime.SendAsync("local", "hello", config, token: Token);
        Assert.Equal(RunStatus.Failed, (await run!.Completion.WaitAsync(Token)).Status);
        Assert.Equal(0, server.RequestCount);
        var payload = runtime.Store.ReadSnapshot("local")!.Messages.Single(m => m.Role == StoredMessageRole.Model).Payload;
        Assert.Equal("instruction_storage", payload.Element.GetProperty("errorCode").GetString());
        Assert.Equal("instruction_storage", payload.Element.GetProperty("segments").EnumerateArray().Last().GetProperty("errorCode").GetString());
        Assert.DoesNotContain(paths.Root, payload.Json);
        Assert.Throws<IOException>(() => runtime.Memories.Create("note", "blocked"));
        Assert.Empty(outside.EnumerateFileSystemInfos());
    }
}
