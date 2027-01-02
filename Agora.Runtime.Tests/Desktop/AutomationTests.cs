using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AutomationTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static readonly DateTimeOffset Epoch = new(2026, 10, 16, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("*/15 9-17 * * 1-5", "2026-10-16T09:01:00Z", "2026-10-16T09:15:00Z")]
    [InlineData("0 0 29 2 *", "2026-10-16T00:00:00Z", "2028-02-29T00:00:00Z")]
    [InlineData("0 0 1 * 1", "2026-10-16T00:00:00Z", "2026-10-19T00:00:00Z")]
    [InlineData("0 0 * * 7", "2026-10-16T00:00:00Z", "2026-10-18T00:00:00Z")]
    public void CronNextUsesFiveFieldsAndCalendarRules(string expression, string after, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), CronExpression.Parse(expression).Next(DateTimeOffset.Parse(after), TimeZoneInfo.Utc));

    [Theory]
    [InlineData("* * * *")]
    [InlineData("60 * * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("1,,2 * * * *")]
    [InlineData("* * * * MON")]
    [InlineData("* * * * 6-2")]
    public void CronRejectsMalformedSchedules(string expression) => Assert.Throws<ArgumentException>(() => CronExpression.Parse(expression));

    [Fact]
    public void CronRetainsDstOverlapAndSkipsGap()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var cron = CronExpression.Parse("30 1 * * *");
        var first = cron.Next(DateTimeOffset.Parse("2026-11-01T04:00:00Z"), zone)!.Value;
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T05:30:00Z"), first);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T06:30:00Z"), cron.Next(first, zone));
        Assert.Equal(DateTimeOffset.Parse("2026-03-09T06:30:00Z"),
            CronExpression.Parse("30 2 * * *").Next(DateTimeOffset.Parse("2026-03-08T05:00:00Z"), zone));
    }

    [Fact]
    public void ClaimsAndRestartNeverReplayOrReviveLoops()
    {
        var paths = DesktopRuntimeTests.Paths();
        var store = new AutomationStore(paths.Root);
        store.SaveTask(new("t", "Task", "prompt", "* * * * *", null, "model", "", TimeZoneInfo.Utc.Id, true), Epoch);
        var task = Assert.Single(store.Tasks);
        Assert.True(store.ClaimTask(task, "c", Epoch.AddMinutes(1)));
        Assert.False(store.ClaimTask(task, "c", Epoch.AddMinutes(1)));
        var loop = store.StartLoop("c", 10, 2, "  ", Epoch);
        Assert.Equal("Continue.", loop.Prompt);
        var claimed = store.ClaimLoop(loop, Epoch.AddSeconds(10))!;
        Assert.Null(store.ClaimLoop(loop, Epoch.AddSeconds(10)));
        store.StopLoop("c");
        store.Finish("loop", "c", "c", "completed", "r", null, Epoch.AddHours(1), claimed);
        Assert.False(Assert.Single(store.Loops).Active);
        var reopened = new AutomationStore(paths.Root);
        reopened.ReconcileStartup(Epoch.AddDays(1));
        Assert.False(Assert.Single(reopened.Loops).Active);
        Assert.All(reopened.History, value => Assert.NotEqual("claimed", value.Status));
        Assert.Equal(Epoch.AddDays(1).AddMinutes(1), Assert.Single(reopened.Tasks).NextFireAt);
    }

    [Fact]
    public async Task TaskClaimsBeforeNetworkAndUsesOrdinaryToolPipelineWithoutRecursiveAutomation()
    {
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Interlocked.Increment(ref pass) == 1
                ? "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"one\",\"function\":{\"name\":\"memory_create\",\"arguments\":\"{\\\"name\\\":\\\"timer.md\\\",\\\"content\\\":\\\"saved\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"
                : Answer, token);
        });
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: clock);
        runtime.RegisterAutomationProvider(new(server.Endpoint, "model"));
        runtime.Settings.Update(root => root["automationToolsEnabled"] = true);
        runtime.Automation.SaveTask(new("t", "Timer", "scheduled input", "* * * * *", null, "model", "task system", "UTC", true), Epoch);
        clock.Now = Epoch.AddMinutes(1);
        await runtime.TickAutomationAsync();
        var first = await server.NextRequestAsync(Token);
        Assert.Contains("task system", first.Body);
        Assert.DoesNotContain("task_create", first.Body);
        Assert.DoesNotContain("loop_start", first.Body);
        Assert.DoesNotContain("loop_status", first.Body);
        Assert.DoesNotContain("loop_stop", first.Body);
        await runtime.TickAutomationAsync();
        await server.NextRequestAsync(Token);
        await UntilAsync(() => runtime.Automation.History.Single().Status == "completed");
        Assert.Equal(2, server.RequestCount);
        Assert.Equal("saved", runtime.Memories.Read("timer.md"));
        var history = Assert.Single(runtime.Automation.History);
        var graph = runtime.Store.ReadSnapshot(history.ConversationId)!;
        Assert.Single(graph.Runs);
        Assert.Equal(1, graph.Runs[0].CurrentPass);
        Assert.Equal("scheduled input", graph.Conversation.Title);
        Assert.Equal("t", runtime.TaskSource(graph.Conversation));
        Assert.Empty(runtime.ReadChatCatalog());
        Assert.True(runtime.NotifyReplies && runtime.NotifyTasks);
        runtime.Automation.DeleteTask("t");
        Assert.Empty(runtime.Automation.History);
        Assert.Null(runtime.Store.ReadSnapshot(history.ConversationId));
        Assert.Empty(runtime.Store.ReadConversations());
    }

    [Fact]
    public async Task LoopStatusAndStopAreBoundToTheClaimAndRespectBothSwitches()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: new Clock(Epoch));
        var config = new OpenAiChatConfiguration(new Uri("https://example.invalid"), "model");
        runtime.Settings.Update(root => root["automationToolsEnabled"] = true);
        var tools = runtime.BuildTools("c", config, false);
        Task<AgentToolResult> Call(string name, string args = "{}") => tools.ExecuteAsync(
            new ProviderToolCall("call", "call", name, args, JsonSerializer.SerializeToElement(new { })), Token);
        var missing = await Call("loop_status");
        Assert.False(missing.IsError);
        Assert.Equal("""{"active":false,"running":false}""", missing.Content);
        var timer = runtime.Automation.StartLoop("c", 15, 1, "original", Epoch);
        var waiting = JsonSerializer.Deserialize<JsonElement>((await Call("loop_status")).Content);
        Assert.Equal(Epoch.AddSeconds(15).ToUnixTimeMilliseconds(), waiting.GetProperty("next_fire_at").GetInt64());
        Assert.False(waiting.GetProperty("running").GetBoolean());
        var final = runtime.Automation.ClaimLoop(timer, Epoch.AddSeconds(15))!;
        Assert.Null(runtime.Automation.ReadLoopOverview("c").Loop);
        var status = JsonSerializer.Deserialize<JsonElement>((await Call("loop_status")).Content);
        Assert.False(status.GetProperty("active").GetBoolean());
        Assert.True(status.GetProperty("running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("next_fire_at").ValueKind);
        Assert.Equal(1, status.GetProperty("cycle_count").GetInt32());
        Assert.Equal("original", status.GetProperty("prompt").GetString());
        var replacement = runtime.Automation.StartLoop("c", 15, 3, "replacement", Epoch.AddSeconds(15));
        Assert.False(runtime.Automation.TryStopLoop("c", final));
        Assert.Equal(final, runtime.Automation.ReadLoopStatus("c", final).Loop);
        Assert.False(runtime.Automation.ReadLoopStatus("c").Running);
        Assert.True((await Call("loop_stop", """{"conversation_id":"other"}""")).IsError);
        Assert.True((await Call("loop_status", """{"conversation_id":"other"}""")).IsError);
        runtime.Settings.Update(root => root["automationToolsEnabled"] = false);
        Assert.True((await Call("loop_stop")).IsError);
        Assert.True((await Call("loop_status")).IsError);
        Assert.Equal(replacement, Assert.Single(runtime.Automation.Loops));
    }

    [Fact]
    public async Task LoopCanStopItselfAndFinishItsOwnReply()
    {
        var pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var n = Interlocked.Increment(ref pass);
            var tool = n == 2 ? "loop_status" : "loop_stop";
            var response = new { choices = new[] { new { delta = new { tool_calls = new[] {
                new { index = 0, id = "call" + n, function = new { name = tool, arguments = "{}" } }
            } }, finish_reason = "tool_calls" } } };
            await LoopbackProviderServer.WriteAsync(stream, n is 2 or 3
                ? "data: " + JsonSerializer.Serialize(response) + "\n\ndata: [DONE]\n\n" : Answer, token);
        });
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: clock);
        runtime.Settings.Update(root => root["automationToolsEnabled"] = true);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        runtime.RegisterAutomationProvider(config);
        await (await runtime.SendAsync("c", "seed", config, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        runtime.StartLoop("c", 10, 3, "check");
        clock.Now = Epoch.AddSeconds(10);
        await runtime.TickAutomationAsync();
        var request = await server.NextRequestAsync(Token);
        using var doc = JsonDocument.Parse(request.Body);
        var names = doc.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .Where(n => n!.StartsWith("loop_") || n.StartsWith("task_")).Order().ToArray();
        Assert.Equal(new[] { "loop_status", "loop_stop" }, names);
        Assert.Contains("cycle_count", (await server.NextRequestAsync(Token)).Body);
        Assert.Contains("stopped", (await server.NextRequestAsync(Token)).Body);
        await UntilAsync(() => runtime.Automation.History.Single().Status == "completed");
        var loop = Assert.Single(runtime.Automation.Loops);
        Assert.False(loop.Active);
        Assert.Equal(1, loop.CycleCount);
        Assert.False(runtime.Automation.ReadLoopStatus("c").Running);
        await runtime.SetChatToolGroupAsync("c", "automation", false);
        Assert.DoesNotContain(runtime.BuildTools("c", config, false).Entries, t => t.Name == "loop_status");
        clock.Now = Epoch.AddHours(1);
        await runtime.TickAutomationAsync();
        Assert.Equal(4, server.RequestCount);
    }

    [Fact]
    public async Task LoopDefersBehindFifoStopsOnlyTimerAndRespectsCycleLimit()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pass = 0;
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            if (Interlocked.Increment(ref pass) == 2) await hold.Task.WaitAsync(token);
            await LoopbackProviderServer.WriteAsync(stream, Answer, token);
        });
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: clock);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var origins = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        runtime.Host.ReplyFinished += (_, _, _, automated) => origins.Enqueue(automated);
        runtime.RegisterAutomationProvider(config);
        await (await runtime.SendAsync("c", "seed", config, token: Token))!.Completion.WaitAsync(Token);
        await server.NextRequestAsync(Token);
        var before = runtime.Store.ReadSnapshot("c")!.Conversation.LastUpdated;
        runtime.StartLoop("c", 10, 2);
        clock.Now = Epoch.AddSeconds(10);
        await runtime.TickAutomationAsync();
        var wire = await server.NextRequestAsync(Token);
        Assert.Contains("Continue.", wire.Body);
        Assert.DoesNotContain("loop_start", wire.Body);
        var receipt = await runtime.SendOrQueueAsync("c", "human FIFO", config, Token);
        Assert.True(receipt.Queued);
        runtime.StopLoop("c");
        Assert.IsType<RunState.Active>(await runtime.Host.OpenConversation("c").ReadStateAsync());
        Assert.Equal(before, runtime.Store.ReadSnapshot("c")!.Conversation.LastUpdated);
        hold.TrySetResult();
        Assert.Contains("human FIFO", (await server.NextRequestAsync(Token)).Body);
        await UntilAsync(async () => await runtime.Host.OpenConversation("c").ReadStateAsync() is RunState.Idle);
        Assert.False(Assert.Single(runtime.Automation.Loops).Active);
        runtime.StartLoop("c", 10, 1, "last cycle");
        clock.Now = Epoch.AddSeconds(20);
        await runtime.TickAutomationAsync();
        Assert.Contains("last cycle", (await server.NextRequestAsync(Token)).Body);
        await UntilAsync(() => runtime.Automation.History.Count(value => value.Status == "completed") == 2);
        Assert.Equal(1, Assert.Single(runtime.Automation.Loops).CycleCount);
        Assert.False(Assert.Single(runtime.Automation.Loops).Active);
        clock.Now = Epoch.AddDays(1);
        await runtime.TickAutomationAsync();
        Assert.Equal(4, server.RequestCount);
        await UntilAsync(() => origins.Count == 4);
        Assert.Equal(new[] { false, true, false, true }, origins.ToArray());
    }

    [Fact]
    public async Task MissingSessionFailsOccurrenceWithoutReadingCredentialsAndRunNowPreservesSchedule()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        runtime.Automation.SaveTask(new("t", "Task", "prompt", "* * * * *", null, "model", "", "UTC", true), Epoch);
        var next = runtime.Automation.Tasks[0].NextFireAt;
        await runtime.RunTaskNowAsync("t");
        Assert.Equal(next, runtime.Automation.Tasks[0].NextFireAt);
        Assert.Equal("failed", Assert.Single(runtime.Automation.History).Status);
        Assert.Empty(runtime.Store.ReadConversations());
    }

    [Fact]
    public async Task DefaultTaskFollowsSelectedModelAndExplicitPromptWithoutRewritingTheTask()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, Answer, token);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.RegisterAutomationProvider(new(server.Endpoint, "Relay:second"));
        runtime.Automation.SaveTask(new("t", "Test", "question", "", null, "", "", "UTC", SystemPromptId: "chosen"), Epoch);
        runtime.Settings.Update(root =>
        {
            root["activeProvider"] = "Relay";
            root["activeModel"] = "second";
            root["activeSystemPromptId"] = "global";
            root["systemPrompts"] = System.Text.Json.Nodes.JsonNode.Parse(
                """[{"id":"global","title":"Global","content":"global text"},{"id":"chosen","title":"Choice","content":"selected instruction"}]""");
        });
        await runtime.RunTaskNowAsync("t");
        var request = await server.NextRequestAsync(Token);
        Assert.Contains("selected instruction", request.Body);
        Assert.DoesNotContain("global text", request.Body);
        await UntilAsync(() => runtime.Automation.History.Single().Status == "completed");
        var chatId = runtime.Automation.History.Single().ConversationId;
        var previews = runtime.Store.ReadTaskPreviews([chatId, "missing"]);
        Assert.Equal("answer", Assert.Single(previews).Value.Preview);
        Assert.Equal(chatId, previews[chatId].Conversation.Id);
        var saved = Assert.Single(AutomationStore.DecodeNativeTasks(runtime.Automation.ExportNativeTasks()));
        Assert.Equal("", saved.Model);
        Assert.Equal("chosen", saved.SystemPromptId);
        runtime.Automation.SaveTask(saved with { SystemPromptId = null }, Epoch);
        await runtime.RunTaskNowAsync("t");
        Assert.Contains("global text", (await server.NextRequestAsync(Token)).Body);
    }

    [Fact]
    public void EditingKeepsTaskOrderAndDeletionPrunesOnlyItsOwnFinishedHistory()
    {
        var store = new AutomationStore(DesktopRuntimeTests.Paths().Root);
        foreach (var id in new[] { "first", "second" })
        {
            store.SaveTask(new(id, id, "prompt", "0 9 * * *", null, "", "", "UTC"), Epoch);
            Assert.True(store.ClaimTask(store.Tasks.Last(), id + "-chat", Epoch, true));
            if (id == "first") store.RemoveTaskHistoryForConversation(id + "-chat");
            Assert.Throws<InvalidOperationException>(() => store.DeleteTask(id));
            store.Finish("task", id, id + "-chat", "completed", "run", null, Epoch);
            if (id == "first") Assert.Empty(store.History);
        }
        store.SaveTask(store.Tasks.First() with { Enabled = true }, Epoch);
        Assert.Equal(["first", "second"], store.Tasks.Select(task => task.Id));
        store.DeleteTask("first");
        Assert.Equal("second", Assert.Single(store.History).SourceId);
        store.RemoveTaskHistoryForConversation("second-chat");
        Assert.Empty(store.History);
        Assert.Equal("second", Assert.Single(store.Tasks).Id);
    }

    [Fact]
    public async Task SchedulerRetriesDiagnosticPersistenceAndNeverStoresSensitiveExceptionMessages()
    {
        var paths = DesktopRuntimeTests.Paths();
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(paths, clock: clock);
        runtime.Automation.SaveTask(new("bad", "Broken", "prompt", "* * * * *", null, "", "", "UTC", true), Epoch);
        int notices = 0;
        runtime.AutomationFailed += _ => Interlocked.Increment(ref notices);
        using var db = SqliteStorageSchemaTests.Open(paths.Database);
        SqliteStorageSchemaTests.Sql(db, """
            CREATE TRIGGER prevent_claim BEFORE UPDATE ON automation_state
            BEGIN SELECT RAISE(ABORT,'simulated_private_text'); END;
            """);
        clock.Now = Epoch.AddMinutes(1);
        await runtime.TickAutomationAsync();
        await runtime.TickAutomationAsync();
        Assert.Equal(1, Volatile.Read(ref notices));
        Assert.Equal("SqliteException", runtime.AutomationError);
        SqliteStorageSchemaTests.Sql(db, "DROP TRIGGER prevent_claim");
        await runtime.TickAutomationAsync();
        await runtime.TickAutomationAsync();
        var issue = Assert.Single(runtime.Automation.ReadTaskOverview().Failures);
        Assert.Equal(new AutomationFailure("task:bad", "SqliteException", clock.Now), issue);
        Assert.DoesNotContain("simulated_private_text", JsonSerializer.Serialize(issue));
        Assert.Equal(issue, Assert.Single(new AutomationStore(paths.Root, runtime.Store).Failures));
        Assert.False(runtime.Automation.RecordFailure(issue with { At = issue.At.AddSeconds(1) }));
        runtime.Automation.DeleteTask("bad");
        Assert.Empty(runtime.Automation.Failures);
    }

    [Fact]
    public void DeletionOfActiveClaimIsFinalEvenAcrossRestartAndLoopIssuesStayPerConversation()
    {
        var root = DesktopRuntimeTests.Paths().Root;
        var store = new AutomationStore(root);
        store.SaveTask(new("task", "name", "prompt", "", null, "", "", "UTC"), Epoch);
        Assert.True(store.ClaimTask(Assert.Single(store.Tasks), "removed", Epoch, true));
        store.StartLoop("loop-chat", 60, 2, null, Epoch);
        var failure = new AutomationFailure("loop:loop-chat", "IOException", Epoch);
        Assert.True(store.RecordFailure(failure));
        Assert.True(store.RecordFailure(new("scheduler", "TimeoutException", Epoch)));
        store.RemoveTaskHistoryForConversation("removed");
        var reopened = new AutomationStore(root);
        reopened.ReconcileStartup(Epoch.AddDays(1));
        Assert.Empty(reopened.History);
        Assert.Equal(failure, reopened.ReadLoopOverview("loop-chat").Failure);
        Assert.Null(reopened.ReadLoopOverview("other").Failure);
        reopened.RemoveTaskHistoryForConversation("loop-chat");
        Assert.Empty(reopened.Loops);
        Assert.Equal("scheduler", Assert.Single(reopened.Failures).Key);
    }

    [Fact]
    public void StaleTaskEditorCannotOverwriteOrRecreateAnotherRevision()
    {
        var store = new AutomationStore(DesktopRuntimeTests.Paths().Root);
        var first = store.SaveTaskEdit(null, new("t", "First", "prompt", "", null, "", "", "UTC"), Epoch);
        var current = store.SaveTaskEdit(first, first with { Name = "Latest" }, Epoch);
        Assert.Throws<InvalidOperationException>(() => store.SaveTaskEdit(first, first, Epoch));
        Assert.Equal(current, Assert.Single(store.Tasks));
        store.DeleteTask(first.Id);
        Assert.Throws<InvalidOperationException>(() => store.SaveTaskEdit(current, current, Epoch));
        Assert.Empty(store.Tasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecreatingAnIdenticalTaskInvalidatesAnOpenEditorAndAnOldClaim(bool replaceArchive)
    {
        var store = new AutomationStore(DesktopRuntimeTests.Paths().Root);
        var first = store.SaveTaskEdit(null, new("t", "Name", "prompt", "", null, "", "", "UTC"), Epoch);
        if (replaceArchive) store.ImportNativeDefinitions([first], [], replace: true);
        else
        {
            store.DeleteTask(first.Id);
            store.SaveTaskEdit(null, first, Epoch);
        }
        Assert.Throws<InvalidOperationException>(() => store.SaveTaskEdit(first, first with { Prompt = "stale" }, Epoch));
        Assert.False(store.ClaimTask(first, "old", Epoch, manual: true));
        Assert.Equal(0, store.StartLoop("unrelated", 60, 2, null, Epoch).Revision);
        Assert.Empty(store.History);
        Assert.Equal("prompt", Assert.Single(store.Tasks).Prompt);
    }

    [Fact]
    public async Task DoubleRunCannotStealTheScheduledOccurrenceOrDropTheActiveClaim()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await release.Task.WaitAsync(token);
            await LoopbackProviderServer.WriteAsync(stream, Answer, token);
        });
        var clock = new Clock(Epoch);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), clock: clock);
        runtime.RegisterAutomationProvider(new(server.Endpoint, "model"));
        var task = runtime.Automation.SaveTaskEdit(null,
            new("t", "Timer", "scheduled", "* * * * *", null, "model", "", "UTC", true), Epoch);
        try
        {
            Assert.NotNull(await runtime.RunTaskNowAsync(task));
            await server.NextRequestAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Null(await runtime.RunTaskNowAsync(task));
            Assert.Throws<InvalidOperationException>(() => runtime.Automation.DeleteTask(task));
            clock.Now = Epoch.AddMinutes(1);
            await runtime.TickAutomationAsync();
            Assert.Equal(task, Assert.Single(runtime.Automation.Tasks));
            Assert.Equal("claimed", Assert.Single(runtime.Automation.History).Status);
        }
        finally { release.TrySetResult(); }
        await UntilAsync(() => runtime.Automation.History.Single().Status == "completed");
        await UntilAsync(async () =>
        {
            await runtime.TickAutomationAsync();
            return runtime.Automation.History.Count == 2;
        });
        await UntilAsync(() => runtime.Automation.History.All(h => h.Status == "completed"));
        Assert.Equal(Epoch.AddMinutes(2), Assert.Single(runtime.Automation.Tasks).NextFireAt);
        Assert.Equal(2, server.RequestCount);
    }

    [Fact]
    public async Task StaleRunAndDeleteActionsCannotTargetAnotherTaskRevisionOrItsHistory()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var store = runtime.Automation;
        var original = store.SaveTaskEdit(null, new("t", "Name", "prompt", "", null, "model", "", "UTC"), Epoch);
        var edited = store.SaveTaskEdit(original, original with { Prompt = "edited" }, Epoch);
        Assert.Null(await runtime.RunTaskNowAsync(original));
        Assert.Throws<InvalidOperationException>(() => store.DeleteTask(original));
        Assert.Empty(store.History);
        store.DeleteTask(edited);
        var replacement = store.SaveTaskEdit(null, original, Epoch);
        Assert.Null(await runtime.RunTaskNowAsync(original));
        Assert.True(store.ClaimTask(replacement, "present", Epoch, manual: true));
        Assert.Throws<InvalidOperationException>(() => store.DeleteTask(replacement));
        store.Finish("task", replacement.Id, "present", "completed", null, null, Epoch);
        Assert.Throws<InvalidOperationException>(() => store.DeleteTask(original));
        Assert.Equal(replacement, Assert.Single(store.Tasks));
        Assert.Equal("present", Assert.Single(store.History).ConversationId);
        store.DeleteTask(replacement);
        Assert.Empty(store.Tasks);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task UnreadableDefaultModelDoesNotLeaveTaskRunning()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Automation.SaveTask(new("t", "Default", "prompt", "", null, "", "", "UTC"), Epoch);
        await File.WriteAllTextAsync(paths.Settings, """{"version":99}""", Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => runtime.RunTaskNowAsync("t"));
        Assert.Equal("failed", Assert.Single(runtime.Automation.History).Status);
        runtime.Automation.DeleteTask("t");
    }

    private const string Answer = "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));
    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await condition()) await Task.Delay(10, deadline.Token);
    }
}
