using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloInteractionTests
{
    [Fact]
    public void ApprovalPreviewKeepsWriteBodyCommandOptionsAndSingleEditDeletions()
    {
        static System.Text.Json.Nodes.JsonObject Args(string input) =>
            System.Text.Json.Nodes.JsonNode.Parse(input)!.AsObject();
        var write = ShellApprovalTool.Capture("file_write",
            Args("""{"path":"a","content":"  \n","description":"Write a","expected_sha256":"sha","secret":"ignored"}"""))!;
        Assert.Equal("  \n", write.Arguments.GetProperty("content").GetString());
        Assert.Equal("sha", write.Arguments.GetProperty("expected_sha256").GetString());
        Assert.False(write.Arguments.TryGetProperty("secret", out _));
        var edit = ShellApprovalTool.Capture("file_edit",
            Args("""{"path":"a","old_string":"line","new_string":"","replace_all":true}"""))!;
        Assert.Equal("", edit.Arguments.GetProperty("new_string").GetString());
        Assert.True(edit.Arguments.GetProperty("replace_all").GetBoolean());
        var shell = ShellApprovalTool.Capture("shell_exec",
            Args("""{"command":"echo ok","workdir":"work","background":true,"timeout_ms":124,"server":"local"}"""))!;
        Assert.Equal("work", shell.Arguments.GetProperty("workdir").GetString());
        Assert.True(shell.Arguments.GetProperty("background").GetBoolean());
        Assert.Equal(124, shell.Arguments.GetProperty("timeout_ms").GetInt32());
        Assert.False(shell.Arguments.TryGetProperty("server", out _));
        var large = Args("""{"path":"a"}""");
        large["content"] = new string('x', 24_001);
        Assert.Null(ShellApprovalTool.Capture("file_write", large));
        Assert.Null(ShellApprovalTool.Capture("file_multi_edit", Args("""{"edits":[{},null]}""")));
        Assert.Null(ShellApprovalTool.Capture("unsupported", new()));
    }

    [Fact]
    public async Task StoppedToolOnlyTurnsAndErrorsKeepTheirNativeDisplayParts()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var session = new FiloSession(runtime);
        JsonElement[] Display(StoredMessageStatus status, object payload, string id = "answer")
        {
            var row = new StoredMessage(id, "c", "u", "run", 1, StoredMessageRole.Model, status, 1,
                payload: new JsonObjectPayload(JsonSerializer.Serialize(payload)));
            return JsonSerializer.SerializeToElement(session.Project(row, null, null),
                JsonSerializerOptions.Web).EnumerateArray().ToArray();
        }
        var shell = new
        {
            type = "tool", toolName = "shell_exec", toolState = "succeeded", toolTarget = "lab",
            toolArgs = "{\"command\":\"pwd\"}", toolResult = "model", toolResultText = "readable",
            toolStructuredResult = "{\"exit_code\":0,\"output\":\"work\"}", responseOutputItems = "private"
        };
        var rows = Display(StoredMessageStatus.Stopped, new { segments = new[] { shell, shell } });
        Assert.Equal(2, rows.Length);
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("generationStatus").ValueKind);
        Assert.Equal("stopped", rows[1].GetProperty("generationStatus").GetString());
        Assert.All(rows, row =>
        {
            var activity = row.GetProperty("activity");
            Assert.Equal("succeeded", activity.GetProperty("state").GetString());
            Assert.Equal("lab", activity.GetProperty("target").GetString());
            Assert.Equal("model", activity.GetProperty("result").GetString());
            Assert.Equal("readable", activity.GetProperty("resultText").GetString());
            Assert.Contains("exit_code", activity.GetProperty("structuredResult").GetString());
            Assert.DoesNotContain("private", row.GetRawText());
        });
        var failed = Display(StoredMessageStatus.Error, new { segments = new object[] {
            new { type = "answer", content = "partial" }, new { type = "error", content = "timeout", errorCode = "provider_timeout" }
        }});
        Assert.False(failed[0].GetProperty("error").GetBoolean());
        Assert.True(failed[1].GetProperty("error").GetBoolean());
        Assert.Equal("provider_timeout", failed[1].GetProperty("errorCode").GetString());
        Assert.Equal("failed", failed[1].GetProperty("generationStatus").GetString());
        var retry = new { retryAttempt = 2, retryMaximum = 7 };
        var active = Assert.Single(Display(StoredMessageStatus.Sending, retry)).GetProperty("retry");
        Assert.Equal(2, active.GetProperty("attempt").GetInt32());
        Assert.Equal(7, active.GetProperty("maximum").GetInt32());
        var stopped = Assert.Single(Display(StoredMessageStatus.Stopped, retry));
        Assert.Equal("stopped", stopped.GetProperty("generationStatus").GetString());
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("retry").ValueKind);
        var compact = Assert.Single(Display(StoredMessageStatus.Stopped, retry, "compact_c"));
        Assert.Equal(JsonValueKind.Null, compact.GetProperty("generationStatus").ValueKind);
        Assert.Equal("stopped", compact.GetProperty("compaction").GetString());
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("compactDetail").ValueKind);
        foreach (var (status, state) in new[] {
            (StoredMessageStatus.Sending, "running"), (StoredMessageStatus.Success, "completed"),
            (StoredMessageStatus.Stopped, "stopped"), (StoredMessageStatus.Error, "failed") })
        {
            var marker = Assert.Single(Display(status, new {
                text = "visible summary", statusDetail = "visible failure", error = "unused",
                segments = new[] { shell }, responseOutputItems = "private",
            }, "compact_abc"));
            Assert.Equal(state, marker.GetProperty("compaction").GetString());
            Assert.Equal("", marker.GetProperty("text").GetString());
            Assert.Equal(state == "failed" ? "visible summary\n\nvisible failure" : "visible summary",
                marker.GetProperty("compactDetail").GetString());
            Assert.DoesNotContain("private", marker.GetRawText());
            Assert.DoesNotContain("unused", marker.GetRawText());
        }
    }

    [Theory]
    [InlineData("calling", "running")]
    [InlineData("searching", "running")]
    [InlineData("in_progress", "running")]
    [InlineData("completed", "succeeded")]
    [InlineData("empty", "succeeded")]
    [InlineData("timed_out", "failed")]
    [InlineData("cancelled", "stopped")]
    public void HostedToolStatesUseTheRemoteVocabulary(string wire, string expected)
    {
        var tool = JsonSerializer.SerializeToElement(new { type = "hosted_tool", toolName = "web_search",
            toolState = wire, toolArgs = new { query = "facts" }, toolProgress = "fetching" });
        var value = JsonSerializer.SerializeToElement(FiloSession.ToolActivity(tool, 33, StoredMessageStatus.Sending));
        Assert.Equal(expected, value.GetProperty("state").GetString());
        Assert.Contains("facts", value.GetProperty("arguments").GetString());
        if (expected == "running") Assert.Equal("fetching", value.GetProperty("result").GetString());
    }

    [Fact]
    public async Task GrantsNameOneLiveShellAndACompleteQuestionSet()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await release.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var session = new FiloSession(runtime);
        var run = (await runtime.SendAsync("c", "hello", new OpenAiChatConfiguration(server.Endpoint, "a"), token: token))!;
        await server.NextRequestAsync(token);
        async Task<JsonElement> Dispatch(object input) => JsonSerializer.SerializeToElement(
            await session.DispatchAsync(JsonSerializer.SerializeToElement(input), token), JsonSerializerOptions.Web);
        async Task<JsonElement> Interactions() =>
            (await Dispatch(new { op = "info", includeInteractions = true })).GetProperty("statuses");
        Assert.False((await Dispatch(new { op = "info" })).TryGetProperty("statuses", out _));
        async Task<JsonElement> Prompt() =>
            (await Dispatch(new { op = "page", id = "c" })).GetProperty("runtime").GetProperty("question");
        Task<JsonElement> Answer(JsonElement question, object answers, string? turn = null) => Dispatch(new { op = "answer", id = "c",
            requestId = question.GetProperty("id").GetString(), turnId = turn ?? question.GetProperty("turnId").GetString(), answers });
        try
        {
            var hidden = runtime.ShellConfirmation.ConfirmAsync("other", "office", "wrong conversation", token);
            Assert.Equal(JsonValueKind.Null, (await Prompt()).ValueKind);
            Assert.Empty((await Interactions()).EnumerateArray());
            Assert.True(runtime.ShellConfirmation.Resolve(runtime.ShellConfirmation.Pending!.Id, false));
            Assert.False(await hidden);
            var ask = runtime.Questions.AskAsync("c", JsonSerializer.SerializeToElement(new
            {
                questions = new object[] { new { question = "Pick two", options = new[] { "A", "B" }, allow_multiple = true },
                    new { question = "Extra" } }
            }), _ => Task.CompletedTask, token);
            var first = runtime.ShellConfirmation.ConfirmAsync("c", "office", "inspect", token);
            var challenge = await Prompt();
            var notice = Assert.Single((await Interactions()).EnumerateArray());
            Assert.True(notice.GetProperty("approval").GetBoolean());
            Assert.Equal(challenge.GetProperty("id").GetString(), notice.GetProperty("requestId").GetString());
            Assert.DoesNotContain("inspect", notice.GetRawText());
            var status = (await Dispatch(new { op = "statuses", ids = new[] { "c", "hidden" } })).GetProperty("statuses");
            var observed = Assert.Single(status.EnumerateArray());
            Assert.True(observed.GetProperty("approval").GetBoolean());
            Assert.Equal("active", observed.GetProperty("status").GetString());
            Assert.Equal(challenge.GetProperty("id").GetString(), observed.GetProperty("requestId").GetString());
            Assert.Equal("commandExecution", challenge.GetProperty("approval").GetString());
            Assert.Equal(challenge.GetProperty("id").GetString(), (await Prompt()).GetProperty("id").GetString());
            var once = new { decision = new[] { "allow-once" } };
            await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(challenge, once, "wrong-turn"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(challenge, new { decision = new[] { "allow-always" } }));
            await Answer(challenge, once);
            Assert.True(await first);
            var body = System.Text.Json.Nodes.JsonNode.Parse("""
                {"path":"a.txt","edits":[{"old_string":"before","new_string":"after","replace_all":true,"junk":"hidden"}],"ignored":"hidden"}
                """)!.AsObject();
            var preview = ShellApprovalTool.Capture("file_multi_edit", body);
            var edit = runtime.ShellConfirmation.ConfirmAsync("c", "office", "Edit a.txt", token, null, preview);
            body["path"] = "changed.txt";
            var patch = await Prompt();
            Assert.Equal("fileChange", patch.GetProperty("approval").GetString());
            var tool = patch.GetProperty("approvalTool");
            Assert.Equal("file_multi_edit", tool.GetProperty("name").GetString());
            Assert.Equal("a.txt", tool.GetProperty("arguments").GetProperty("path").GetString());
            Assert.True(tool.GetProperty("arguments").GetProperty("edits")[0].GetProperty("replace_all").GetBoolean());
            Assert.DoesNotContain("hidden", tool.GetRawText());
            Assert.DoesNotContain("after", (await Interactions()).GetRawText());
            await Answer(patch, new { decision = new[] { "deny" } });
            Assert.False(await edit);
            var second = runtime.ShellConfirmation.ConfirmAsync("c", "office", "next", token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(challenge, once));
            await Answer(await Prompt(), new { decision = new[] { "deny" } });
            Assert.False(await second);
            var questions = await Prompt();
            Assert.True(questions.GetProperty("questions")[0].GetProperty("allowMultiple").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(questions, new { q0 = new[] { "A" } }));
            await Answer(questions, new { q0 = new[] { "A", "B" }, q1 = new[] { "Extra answer" } });
            await ask.WaitAsync(token);
            Assert.Empty(runtime.Questions.Requests);
        }
        finally { release.TrySetResult(); }
        await run.Completion.WaitAsync(token);
        var idle = (await Dispatch(new { op = "list" })).GetProperty("statuses")[0];
        Assert.Equal("idle", idle.GetProperty("status").GetString());
        Assert.Equal(run.Identity.RunId, idle.GetProperty("completedTurnId").GetString());
        var delivered = false;
        await runtime.Questions.AskAsync("c", JsonSerializer.SerializeToElement(new { question = "Later", blocking = false }),
            _ => { delivered = true; return Task.CompletedTask; }, token);
        var later = await Prompt();
        Assert.True(later.GetProperty("async").GetBoolean());
        var deferred = Assert.Single((await Interactions()).EnumerateArray());
        Assert.False(deferred.GetProperty("approval").GetBoolean());
        Assert.Equal(later.GetProperty("id").GetString(), deferred.GetProperty("requestId").GetString());
        Assert.DoesNotContain("Later", deferred.GetRawText());
        await Answer(later, new { q0 = new[] { "delayed" } });
        Assert.True(delivered);
        Assert.Empty((await Interactions()).EnumerateArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(later, new { q0 = new[] { "duplicate" } }));
    }
}
