using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AgentParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Uri Endpoint = new("https://test.invalid/v1/chat/completions");
    private static readonly OpenAiChatConfiguration Config = new(Endpoint, "root");
    private sealed class Provider(Func<JsonElement, string> next, TaskCompletionSource? holdWorker = null, Task? release = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (holdWorker != null && doc.RootElement.GetProperty("model").GetString() == "worker")
            {
                holdWorker.TrySetResult();
                await (release ?? Task.Delay(Timeout.Infinite, token)).WaitAsync(token);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + next(doc.RootElement) + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Reply(string content) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content }, finish_reason = "stop" } } });
    private static string Calls(params (string name, object args)[] tools) =>
        JsonSerializer.Serialize(new { choices = new[] { new
        {
            delta = new { tool_calls = tools.Select((tool, index) => new { index, id = Guid.NewGuid().ToString("N"),
                type = "function", function = new { name = tool.name, arguments = JsonSerializer.Serialize(tool.args) } }) },
            finish_reason = "tool_calls"
        } } });
    private static ProviderToolCall Tool(string name, object args) =>
        new("test", "id", name, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public async Task RemoteChildUsesItsOwnIdleGraphForMessageActions()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pass = 0;
        using var client = new HttpClient(new Provider(_ => Interlocked.Increment(ref pass) == 1
            ? Calls(("agent_spawn", new { name = "child", task = "work", model_id = "Relay:worker" }))
            : Reply("done"), entered, release.Task));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["root", "worker"]));
        runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
        runtime.Settings.Update(s =>
        {
            s["subagentToolsEnabled"] = true;
            s["subagentEnabledModels"] = new JsonArray("Relay:worker");
        });
        using var session = new FiloSession(runtime);
        var parent = await runtime.SendAsync("parent", "delegate", runtime.ReadChatModels("Relay:root").Configuration!, token: token);
        await entered.Task.WaitAsync(token);
        await parent!.Completion.WaitAsync(token);
        var id = Assert.Single(runtime.Store.ReadAgents("parent")).Id;
        async Task<JsonElement> Dispatch(object command) => JsonSerializer.SerializeToElement(
            await session.DispatchAsync(JsonSerializer.SerializeToElement(command), token), JsonSerializerOptions.Web);
        async Task<JsonElement[]> Rows(bool idle = true)
        {
            while (idle && runtime.ReadGeneratingConversations().Contains(id)) await Task.Delay(15, token);
            return (await Dispatch(new { op = "page", id })).GetProperty("messages").EnumerateArray().ToArray();
        }
        static JsonElement Grant(JsonElement row) => row.GetProperty("actions");
        Task<JsonElement> Act(JsonElement row, string action, string? owner = null) =>
            Dispatch(new { op = "message-action", id = owner ?? id, action, text = "changed",
                messageId = Grant(row).GetProperty("messageId").GetString(),
                revision = Grant(row).GetProperty("revision").GetString() });
        var running = await Rows(false);
        Assert.NotEmpty(running);
        Assert.All(running, row => Assert.Equal(JsonValueKind.Null, Grant(row).ValueKind));
        runtime.Settings.Update(s => s["subagentToolsEnabled"] = false);
        release.SetResult();
        var before = await Rows();
        Assert.True(Grant(before[^1]).GetProperty("regenerate").GetBoolean());
        Assert.True(Grant(before[^1]).GetProperty("fork").GetBoolean());
        Assert.False(Grant(before[0]).GetProperty("delete").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(before[^1], "regenerate", "parent"));
        var fork = await Act(before[^1], "fork");
        Assert.Null(SqliteConversationStore.AgentParent(runtime.Store.ReadChatHeader(fork.GetProperty("sessionId").GetString()!)));
        var receipt = await Act(before[^1], "regenerate");
        var after = await Rows();
        Assert.Equal(receipt.GetProperty("turnId").GetString(), after[^1].GetProperty("turnId").GetString());
        Assert.Equal(2, Grant(after[^1]).GetProperty("branchCount").GetInt32());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(before[^1], "regenerate"));
        // The parent can acknowledge the new result just after the child published its idle page.
        var pending = runtime.Store.ReadChatHeader(id)!;
        runtime.Store.DismissAgentResult("parent", id, pending.Payload.Element.GetProperty("subagentResultId").GetString()!);
        var delivered = runtime.Store.ReadChatHeader(id)!;
        Assert.NotEqual(pending.DataChangedAt, delivered.DataChangedAt);
        Assert.Equal(Grant(after[^1]).GetProperty("revision").GetString(),
            Grant((await Rows())[^1]).GetProperty("revision").GetString());
        var previous = await Act(after[^1], "previous");
        Assert.Equal(before[^1].GetProperty("nativeId").GetString(), previous.GetProperty("targetMessageId").GetString());
        await Act((await Rows())[^1], "next");
        await Act((await Rows())[^1], "delete");
        Assert.Equal(1, Grant((await Rows())[^1]).GetProperty("branchCount").GetInt32());
        await Act((await Rows())[0], "edit");
        Assert.Equal("changed", (await Rows())[0].GetProperty("text").GetString());
        Assert.Equal(id, Assert.Single(runtime.Store.ReadAgents("parent")).Id);
        Assert.Single(runtime.Store.ReadSnapshot("parent")!.Runs);
    }

    [Fact]
    public async Task PlanPersistsAtToolBoundaryAndRejectsStaleWrites()
    {
        var paths = DesktopRuntimeTests.Paths();
        int pass = 0;
        using var client = new HttpClient(new Provider(request => ++pass == 1 ? Calls(
            ("todo_update", new { todos = new[] { new { content = "one", status = "in_progress" } } }),
            ("goal_update", new { objective = "objective", status = "active" }),
            ("todo_update", new { todos = new[] { new { content = "invalid", status = "bogus" } } }),
            ("goal_update", new { objective = "invalid", status = "clear" })) : Reply("done")));
        await using (var runtime = new DesktopRuntime(paths, client))
        {
            var run = await runtime.SendAsync("p", "input", Config, token: Token);
            Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(Token)).Status);
            var update = Tool("goal_update", new { objective = "", status = "clear" });
            Assert.True((await runtime.BuildTools("p", Config, false).ExecuteAsync(update, Token, run.Identity)).IsError);
            Assert.Throws<InvalidOperationException>(() => runtime.Store.SetPlan(run.Identity, true, null));
        }
        await using var reopened = new DesktopRuntime(paths, client);
        var plan = DesktopRuntime.ReadPlan(reopened.Store.ReadChatHeader("p"));
        Assert.Equal("one", Assert.Single(plan.Todos).Content);
        Assert.Equal("objective", plan.Goal?.Objective);
        await reopened.SetChatToolGroupAsync("p", "todo", false);
        Assert.DoesNotContain(reopened.BuildTools("p", Config, false).Entries, t => t.Name is "goal_read" or "todo_read");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanAfterCompactFiltersOnlyProjectionEvenWhenReenabled(bool enabled)
    {
        int count = 0;
        var requests = new List<string>();
        using var http = new HttpClient(new Provider(root =>
        {
            requests.Add(root.GetProperty("messages").ToString());
            return ++count == 1 ? Calls(("goal_update", new { objective = "plan<one>", status = "active" })) : Reply("done");
        }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Assert.True(runtime.PlanAfterCompact);
        runtime.Settings.Update(s => s["planAfterCompact"] = enabled);
        await (await runtime.SendAsync("plan", "test", Config, token: Token))!.Completion.WaitAsync(Token);
        await (await runtime.CompactAsync("plan", Config, retainCount: 0, token: Token))!.Completion.WaitAsync(Token);
        var summary = runtime.Store.ReadSnapshot("plan")!.Messages.Single(m => m.Id.StartsWith("compact_", StringComparison.Ordinal));
        Assert.True(summary.Payload.Element.TryGetProperty("planSnapshotJson", out var snapshot));
        using var frozen = JsonDocument.Parse(snapshot.GetString()!);
        Assert.Equal("plan<one>", frozen.RootElement.GetProperty("goal").GetProperty("objective").GetString());
        await (await runtime.SendAsync("plan", "continue", Config, token: Token))!.Completion.WaitAsync(Token);
        Assert.Equal(enabled, requests[^1].Contains("conversation_plan"));
        Assert.DoesNotContain(runtime.Store.ReadSnapshot("plan")!.Messages,
            m => m.Role == StoredMessageRole.User && m.Payload.Element.TryGetProperty("planSnapshotJson", out _));
        runtime.Settings.Update(s => s["planAfterCompact"] = true);
        await (await runtime.SendAsync("plan", "resume", Config, token: Token))!.Completion.WaitAsync(Token);
        Assert.Contains("conversation_plan", requests[^1]);
        runtime.Settings.Update(s => { s["goalEnabled"] = false; s["todoEnabled"] = false; });
        await (await runtime.SendAsync("plan", "continue", Config, token: Token))!.Completion.WaitAsync(Token);
        Assert.DoesNotContain("conversation_plan", requests[^1]);
        Assert.Equal("plan<one>", DesktopRuntime.ReadPlan(runtime.Store.ReadChatHeader("plan")).Goal!.Objective);
    }

    [Fact]
    public async Task SkillModificationRequiresReadAndRechecksPermissionsAfterPublication()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        AgentToolRegistry Tools() => runtime.BuildTools("s", Config, false);
        Assert.DoesNotContain(Tools().Entries, t => t.Name.StartsWith("skill_", StringComparison.Ordinal));
        runtime.Settings.Update(s => s["accessSkills"] = true);
        var original = Tools();
        Assert.Equal(5, original.Entries.Count(t => t.Name.StartsWith("skill_", StringComparison.Ordinal)));
        runtime.Settings.Update(s => s["accessSkillsModify"] = false);
        Assert.True((await original.ExecuteAsync(Tool("create_skill_file", new { name = "one", content = "text" }), Token)).IsError);
        Assert.DoesNotContain(Tools().Entries, t => t.Name == "skill_edit");
        runtime.Settings.Update(s => { s["accessSkills"] = false; s["accessSkillsModify"] = true; });
        Assert.True((await original.ExecuteAsync(Tool("skill_list", new { }), Token)).IsError);
        Assert.DoesNotContain(Tools().Entries, t => t.Name.StartsWith("skill_", StringComparison.Ordinal));
        Assert.True(runtime.SkillModifyPreference);
        runtime.Settings.Update(s => s["accessSkills"] = true);
        Assert.False((await Tools().ExecuteAsync(Tool("skill_create", new { name = "one", content = "text" }), Token)).IsError);
        Assert.Equal("text", runtime.Skills.Read("one"));
    }

    [Fact]
    public async Task DesktopToolSurfaceUsesAndroidNamesAndHonorsAutomationBoundary()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["root", "worker"]));
        runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
        runtime.Settings.Update(s =>
        {
            foreach (string key in new[] { "accessSkills", "shellEnabled", "localShellEnabled", "subagentToolsEnabled",
                "subagentDeleteEnabled", "mcpToolsEnabled", "imageGenEnabled", "webSearchEnabled", "automationToolsEnabled" }) s[key] = true;
            s["subagentEnabledModels"] = new JsonArray("Relay:worker");
            s["imageGenModel"] = "Relay:worker";
        });
        var names = """
            active_memory_read active_memory_update memory_create memory_delete memory_edit memory_list memory_read
            skill_create skill_delete skill_edit skill_list skill_read web_fetch web_search
            file_edit file_glob file_grep file_multi_edit file_read file_view_image file_write file_transfer
            shell_exec shell_job_get shell_job_list shell_job_stop shell_job_wait shell_list
            image_generate goal_read goal_update todo_read todo_update
            agent_delete agent_list agent_send_message agent_spawn agent_stop agent_wait
            conversation_search conversation_list conversation_read
            loop_start loop_status loop_stop task_create task_delete task_list ask_user mcp_call_tool mcp_list_servers mcp_search_tools
            """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var actual = runtime.BuildTools("root", Config, false).Entries.Select(t => t.Name).ToArray();
        Assert.True(names.Order().SequenceEqual(actual.Order()), $"Missing {string.Join(',', names.Except(actual))}. " +
            $"Extra {string.Join(',', actual.Except(names))}. Total {actual.Length}.");
        Assert.DoesNotContain(runtime.BuildTools("root", Config, true).Entries,
            t => t.Name.StartsWith("agent_", StringComparison.Ordinal) || t.Name is "task_create" or "loop_start");
    }

    [Fact]
    public async Task ConcurrentLimitAppliesPerParentAndWakesOnChanges()
    {
        int max = 1;
        var capacity = new AgentCapacity(() => max);
        capacity.Reserve("parent", "first");
        capacity.Reserve("parent", "first");
        capacity.Reserve("another", "independent");
        Assert.Throws<InvalidOperationException>(() => capacity.Reserve("parent", "next"));
        var waiting = capacity.EnterAsync("parent", "next", Token);
        Assert.False(waiting.IsCompleted);
        max = 2;
        capacity.Pulse();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2), Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var cancelled = capacity.EnterAsync("parent", "third", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        max = 1;
        waiting = capacity.EnterAsync("parent", "third", Token);
        capacity.Release("next");
        Assert.False(waiting.IsCompleted);
        capacity.Release("first");
        await waiting.WaitAsync(TimeSpan.FromSeconds(2), Token);
        Assert.Throws<InvalidOperationException>(() => capacity.Reserve("parent", "other"));
    }

    [Fact]
    public async Task DeleteCancelsOnlyOwnedChildrenBeforeRemovingTheGraph()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pass = 0;
        using var client = new HttpClient(new Provider(_ => Interlocked.Increment(ref pass) == 1
            ? Calls(("agent_spawn", new { name = "working", task = "do work", model_id = "Relay:worker" }))
            : Reply("done"), entered));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["root", "worker"]));
        runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
        runtime.Settings.Update(s =>
        {
            s["subagentToolsEnabled"] = true;
            s["subagentEnabledModels"] = new JsonArray("Relay:worker");
        });
        var config = runtime.ReadChatModels("Relay:root").Configuration!;
        var parent = await runtime.SendAsync("parent", "delegate", config, token: Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(6), Token);
        await parent!.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
        var child = Assert.Single(runtime.Store.ReadAgents("parent"));
        var other = await runtime.SendAsync("unrelated", "test", config, token: Token);
        await other!.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
        Assert.Contains(child.Id, runtime.Store.ReadGeneratingConversations());
        var root = runtime.Store.ReadChatHeader("parent")!;
        await runtime.DeleteConversationTreeAsync(root).WaitAsync(TimeSpan.FromSeconds(6), Token);
        Assert.Null(runtime.Store.ReadSnapshot("parent"));
        Assert.Null(runtime.Store.ReadSnapshot(child.Id));
        Assert.NotNull(runtime.Store.ReadSnapshot("unrelated"));
        Assert.Equal(3, pass);
    }

    [Fact]
    public async Task ImportedUndeliveredResultDoesNotTriggerARequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pass = 0;
        using var client = new HttpClient(new Provider(_ => Interlocked.Increment(ref pass) == 1
            ? Calls(("agent_spawn", new { name = "child", task = "work", model_id = "Relay:worker" }))
            : Reply("done"), entered, release.Task));
        var paths = DesktopRuntimeTests.Paths();
        void Configure(DesktopRuntime runtime)
        {
            runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["root", "worker"]));
            runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
            runtime.Settings.Update(s =>
            {
                s["subagentToolsEnabled"] = true;
                s["subagentEnabledModels"] = new JsonArray("Relay:worker");
            });
        }
        await using var source = new DesktopRuntime(paths, client);
        Configure(source);
        var run = await source.SendAsync("parent", "delegate", source.ReadChatModels("Relay:root").Configuration!, token: Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(6), Token);
        await run!.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
        var session = source.Host.OpenConversation(Assert.Single(source.Store.ReadAgents("parent")).Id);
        var complete = await session.InvokeAsync(() => session.CurrentCompletion, Token);
        source.Settings.Update(s => s["subagentToolsEnabled"] = false);
        release.SetResult();
        await complete!.WaitAsync(TimeSpan.FromSeconds(6), Token);
        var saved = Assert.Single(source.Store.ReadAgents("parent")).Payload.Element;
        Assert.False(saved.TryGetProperty("subagentDeliveredResultId", out _));
        var file = Path.Combine(paths.Root, "pending.agora");
        await source.ExportArchiveAsync(file, new(true, false, false), Token);
        using var archive = new NativeArchive(file, Token);
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        Configure(target);
        await target.ImportArchiveAsync(archive, new(NativeImportStrategy.Merge, NativeImportStrategy.Skip, NativeImportStrategy.Skip), Token);
        await target.OpenAsync("parent", Token);
        var restored = Assert.Single(target.Store.ReadAgents("parent")).Payload.Element;
        Assert.Equal(saved.GetProperty("subagentResultId").GetString(), restored.GetProperty("subagentDeliveredResultId").GetString());
        Assert.Empty(await target.Host.OpenConversation("parent").ReadQueueAsync());
        Assert.Equal(3, pass);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentRunsInIsolationAndDeliversExactlyOnce(bool wait)
    {
        var parentPass = 0;
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string Next(JsonElement root)
        {
            var messages = root.GetProperty("messages");
            if (root.GetProperty("model").GetString() == "worker")
            {
                if (!messages.ToString().Contains("worker task") || messages.ToString().Contains("private parent")) errors.Enqueue("history");
                if (root.GetProperty("tools").ToString().Contains("agent_spawn")) errors.Enqueue("nested");
                return Reply("worker answer");
            }
            int pass = Interlocked.Increment(ref parentPass);
            if (pass == 1) return Calls(("agent_spawn", new { name = "worker name", task = "worker task", model_id = "Relay:worker" }));
            if (pass == 2) return wait ? Calls(("agent_wait", new { timeout_ms = 5000 })) : Reply("initial");
            if (messages.ToString().Contains("worker answer")) notification.TrySetResult();
            else errors.Enqueue(messages.ToString());
            return Reply("received");
        }
        using var client = new HttpClient(new Provider(Next));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["root", "worker"]));
        runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
        runtime.Settings.Update(s =>
        {
            s["subagentToolsEnabled"] = true;
            s["subagentEnabledModels"] = new JsonArray("Relay:worker");
        });
        var config = runtime.ReadChatModels("Relay:root").Configuration!;
        var run = await runtime.SendAsync("parent", "private parent", config, token: Token);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(TimeSpan.FromSeconds(12), Token)).Status);
        var child = Assert.Single(runtime.Store.ReadAgents("parent"));
        await notification.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
        Assert.Empty(errors);
        var snapshot = runtime.Store.ReadSnapshot("parent")!;
        Assert.Equal(wait ? 1 : 2, snapshot.Runs.Count);
        var data = runtime.Store.ReadChatHeader(child.Id)!.Payload.Element;
        Assert.Equal(data.GetProperty("subagentResultId").GetString(), data.GetProperty("subagentDeliveredResultId").GetString());
        Assert.Equal(3, parentPass);
        var file = Path.Combine(DesktopRuntimeTests.Paths().Root, "agents.agora");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await runtime.ExportArchiveAsync(file, new(true, false, false), Token);
        using var archive = new NativeArchive(file, Token);
        await using var restored = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        await restored.ImportArchiveAsync(archive, new(NativeImportStrategy.Merge, NativeImportStrategy.Skip, NativeImportStrategy.Skip), Token);
        restored.Settings.Update(s => s["subagentToolsEnabled"] = true);
        await restored.OpenAsync("parent", Token);
        var imported = Assert.Single(restored.Store.ReadAgents("parent")).Payload.Element;
        Assert.Equal(data.GetProperty("subagentResultId").GetString(), imported.GetProperty("subagentDeliveredResultId").GetString());
        Assert.Empty(await restored.Host.OpenConversation("parent").ReadQueueAsync());
        Assert.Equal(3, parentPass);
    }
}
