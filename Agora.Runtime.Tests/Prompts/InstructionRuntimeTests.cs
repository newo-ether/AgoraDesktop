using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class InstructionRuntimeTests
{
    [Fact]
    public void SavedStoresAreSeparateAndEditsPreserveNamesMetadataAndEmptyValues()
    {
        var root = DesktopRuntimeTests.Paths().Root;
        var memory = new InstructionFileStore(Path.Combine(root, "memory"), "meta.json");
        var skill = new InstructionFileStore(Path.Combine(root, "skill"), "meta.json");
        memory.Create("same", "alpha beta", "description");
        skill.Create("same.MD", "skill");
        Assert.Equal("skill", skill.Read("same"));
        memory.Edit("same", "patch", oldString: "beta", newString: "");
        Assert.Equal("alpha ", memory.Read("same.md"));
        memory.Edit("same", "rename", newName: "renamed");
        Assert.Equal("description", Assert.Single(memory.List()).Description);
        Assert.Equal("renamed.md", Assert.Single(memory.List()).Name);
        memory.Edit("renamed", "describe", description: "");
        Assert.Equal("", Assert.Single(memory.List()).Description);
        memory.Edit("renamed", "replace", content: "");
        Assert.Equal("", memory.Read("renamed"));
        memory.Delete("renamed");
        Assert.Empty(memory.List());
        Assert.Single(skill.List());
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("CON")]
    [InlineData("file:stream")]
    public void UnsafeNamesCannotEscapeInstructionStore(string name)
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        Assert.Throws<ArgumentException>(() => store.Create(name, "must not write"));
        Assert.Empty(store.List());
    }

    [Fact]
    public void PatchIsExactOnceAndDuplicateCreateNeverOverwrites()
    {
        var store = new InstructionFileStore(DesktopRuntimeTests.Paths().Root, "meta.json");
        store.Create("file", "repeat repeat");
        Assert.Throws<ArgumentException>(() => store.Edit("file", "patch", oldString: "repeat", newString: "x"));
        Assert.Throws<IOException>(() => store.Create("file", "overwritten"));
        Assert.Equal("repeat repeat", store.Read("file"));
    }

    [Fact]
    public async Task RealToolRoundLateBindsAuthorizedSkillCatalogAndNeverInjectsItWithoutVariable()
    {
        var pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var response = Interlocked.Increment(ref pass) == 1
                ? "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"new_skill\",\"function\":{\"name\":\"skill_create\",\"arguments\":\"{\\\"name\\\":\\\"new\\\",\\\"content\\\":\\\"body\\\",\\\"description\\\":\\\"fresh catalog\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"
                : "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            await LoopbackProviderServer.WriteAsync(stream, response, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["accessSkills"] = true);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model", systemPrompt: _ => ValueTask.FromResult<string?>("before {skill_catalog} after {current_model_id}"));
        var run = await runtime.SendAsync("c", "question", config, token: TestContext.Current.CancellationToken);
        var result = await run!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Persisted);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Null(result.Error);
        using var first = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        using var second = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.Equal("before  after model", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Contains("<available_skills>\nUse the skill file tools to read a relevant skill before following it. " +
            "Only names and descriptions are preloaded.\n- new.md: fresh catalog\n</available_skills>", second.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("body", runtime.Skills.Read("new"));
        runtime.Settings.Update(settings => settings["accessSkills"] = false);
        var next = await runtime.SendAsync("c", "next", config, token: TestContext.Current.CancellationToken);
        await next!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        using var third = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.Equal("before  after model", third.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.DoesNotContain("skill_create", third.RootElement.GetProperty("tools").GetRawText());
        var plain = await runtime.SendAsync("other", "no variable", new OpenAiChatConfiguration(server.Endpoint, "model"), token: TestContext.Current.CancellationToken);
        await plain!.Completion.WaitAsync(TestContext.Current.CancellationToken);
        using var fourth = JsonDocument.Parse((await server.NextRequestAsync(TestContext.Current.CancellationToken)).Body);
        Assert.DoesNotContain(fourth.RootElement.GetProperty("messages").EnumerateArray(), m => m.GetProperty("role").GetString() == "system");
    }
}
