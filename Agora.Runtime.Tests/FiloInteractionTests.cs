using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloInteractionTests
{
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
        async Task<JsonElement> Prompt() =>
            (await Dispatch(new { op = "page", id = "c" })).GetProperty("runtime").GetProperty("question");
        Task<JsonElement> Answer(JsonElement question, object answers, string? turn = null) => Dispatch(new { op = "answer", id = "c",
            requestId = question.GetProperty("id").GetString(), turnId = turn ?? question.GetProperty("turnId").GetString(), answers });
        try
        {
            var hidden = runtime.ShellConfirmation.ConfirmAsync("other", "office", "wrong conversation", token);
            Assert.Equal(JsonValueKind.Null, (await Prompt()).ValueKind);
            Assert.True(runtime.ShellConfirmation.Resolve(runtime.ShellConfirmation.Pending!.Id, false));
            Assert.False(await hidden);
            var ask = runtime.Questions.AskAsync("c", JsonSerializer.SerializeToElement(new
            {
                questions = new object[] { new { question = "Pick two", options = new[] { "A", "B" }, allow_multiple = true },
                    new { question = "Extra" } }
            }), _ => Task.CompletedTask, token);
            var first = runtime.ShellConfirmation.ConfirmAsync("c", "office", "inspect", token);
            var challenge = await Prompt();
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
        await Answer(later, new { q0 = new[] { "delayed" } });
        Assert.True(delivered);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Answer(later, new { q0 = new[] { "duplicate" } }));
    }
}
