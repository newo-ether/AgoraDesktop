using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class BuiltInToolNameTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ProviderToolCall Call(string name) =>
        new("id", "id", name, "{}", JsonSerializer.SerializeToElement(new { }));

    [Theory]
    [InlineData("read_memory_file", "memory_read")]
    [InlineData("list_memory_files", "memory_list")]
    [InlineData("create_memory_file", "memory_create")]
    [InlineData("edit_memory_file", "memory_edit")]
    [InlineData("delete_memory_file", "memory_delete")]
    [InlineData("read_active_memory", "active_memory_read")]
    [InlineData("update_active_memory", "active_memory_update")]
    [InlineData("list_skill_files", "skill_list")]
    [InlineData("read_skill_file", "skill_read")]
    [InlineData("create_skill_file", "skill_create")]
    [InlineData("edit_skill_file", "skill_edit")]
    [InlineData("delete_skill_file", "skill_delete")]
    [InlineData("execute_shell_command", "shell_exec")]
    [InlineData("list_shells", "shell_list")]
    [InlineData("list_shell_jobs", "shell_job_list")]
    [InlineData("get_shell_job", "shell_job_get")]
    [InlineData("wait_for_job", "shell_job_wait")]
    [InlineData("stop_shell_job", "shell_job_stop")]
    [InlineData("create_task", "task_create")]
    [InlineData("list_tasks", "task_list")]
    [InlineData("delete_task", "task_delete")]
    [InlineData("start_loop", "loop_start")]
    [InlineData("stop_loop", "loop_stop")]
    public async Task LegacyCallResolvesOnlyToItsEnabledTool(string legacy, string canonical)
    {
        var tools = new AgentToolRegistry([new AgentTool(canonical, "Test", JsonObjectPayload.Empty,
            (_, _) => Task.FromResult(new AgentToolResult(canonical)))]);
        Assert.Equal(canonical, (await tools.ExecuteAsync(Call(legacy), Token)).Content);
        Assert.Equal(canonical, (await tools.ExecuteAsync(Call(canonical), Token)).Content);
        Assert.True((await new AgentToolRegistry([]).ExecuteAsync(Call(legacy), Token)).IsError);
    }

    [Fact]
    public async Task ToolsSheetSeparatesDisabledFeaturesAndUnconfiguredToolsFromChatToggles()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root =>
        {
            root["subagentToolsEnabled"] = false;
            root["imageGenEnabled"] = true;
            root["accessSkills"] = false;
            root["webSearchEnabled"] = true;
        });
        var config = new OpenAiChatConfiguration(new Uri("https://example.invalid/v1/chat/completions"), "model");
        var groups = runtime.ChatTools("chat", config).ToDictionary(group => group.Id);
        Assert.True(groups["subagent"].FeatureOff);
        Assert.Empty(groups["subagent"].Tools);
        Assert.True(groups["skills"].FeatureOff);
        Assert.Empty(groups["image"].Tools);
        Assert.False(groups["image"].FeatureOff);
        Assert.False(groups["web"].FeatureOff);
        Assert.All(groups.Values.Where(group => group.Tools.Count == 0), group => Assert.False(group.Enabled));
    }

    [Fact]
    public async Task SessionPublishesAndroidNamesAndNeverExposesAliases()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => { root["localShellEnabled"] = true; root["accessSkills"] = true; root["shellEnabled"] = true; root["automationToolsEnabled"] = true; });
        var config = new OpenAiChatConfiguration(new Uri("https://example.invalid/v1/chat/completions"), "model");
        var tools = runtime.BuildTools("chat", config, false);
        string[] expected =
        [
            "memory_list", "memory_read", "memory_create", "memory_edit", "memory_delete",
            "active_memory_read", "active_memory_update",
            "skill_list", "skill_read", "skill_create", "skill_edit", "skill_delete",
            "shell_list", "shell_exec", "shell_job_list", "shell_job_get", "shell_job_wait", "shell_job_stop",
            "file_read", "file_write", "file_edit", "file_glob", "file_grep", "file_view_image", "file_multi_edit", "file_transfer",
            "web_search", "web_fetch", "todo_read", "todo_update", "goal_read", "goal_update",
            "conversation_search", "conversation_list", "conversation_read",
            "task_create", "task_list", "task_delete", "loop_start", "loop_status", "loop_stop", "ask_user"
        ];
        var published = tools.Definitions().Select(t => t!["function"]!["name"]!.GetValue<string>());
        Assert.Equal(expected.Order(), published.Order());
        var displayed = runtime.ChatTools("chat", config).SelectMany(group => group.Tools).Select(t => t.Name);
        Assert.Equal(expected.Order(), displayed.Order());

        var result = await tools.ExecuteAsync(Call("list_memory_files"), Token);
        Assert.False(result.IsError);
        using var payload = JsonDocument.Parse(result.Content);
        Assert.Equal("memory_list", payload.RootElement.GetProperty("type").GetString());

        await runtime.SetChatToolGroupAsync("chat", "memory", false);
        var disabled = runtime.BuildTools("chat", config, false);
        Assert.True((await disabled.ExecuteAsync(Call("list_memory_files"), Token)).IsError);
        Assert.True((await disabled.ExecuteAsync(Call("memory_list"), Token)).IsError);
    }
}
