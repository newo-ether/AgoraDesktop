using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloModelActionsTests
{
    private sealed class Provider : HttpMessageHandler
    {
        internal bool Hold;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Hold)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            const string body = """{"choices":[{"delta":{"content":"reply"},"finish_reason":"stop"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + body + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteCompactRechecksRevisionAndCancellationAfterWaitingForTheMailbox(bool cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var provider = new Provider();
        using var http = new HttpClient(provider);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = new OpenAiChatConfiguration(new Uri("https://test.invalid"), "model");
        SqliteConversationSyncTests.Send(runtime.Store, "c", "first");
        await (await runtime.CompactAsync("c", config, token: token))!.Completion.WaitAsync(token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var marker = Assert.Single(before.Messages, row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
        var target = new RemoteCompactTarget(marker, ChatPath.GraphRevision(before),
            () => Assert.Fail("Cancelled and stale actions must fail before mutation."));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = runtime.Host.OpenConversation("c").InvokeAsync(() =>
        {
            entered.SetResult();
            release.Wait(token);
            return true;
        }, token);
        Task[] commands;
        try
        {
            await entered.Task.WaitAsync(token);
            commands = [runtime.Compaction.RecompactRemoteAsync(target, config, request.Token),
                runtime.Compaction.DeleteRemoteAsync(target, request.Token)];
            Assert.All(commands, command => Assert.False(command.IsCompleted));
            if (cancel) await request.CancelAsync();
            else runtime.Store.RenameConversation(before.Conversation, "new title", before.Conversation.DataChangedAt + 1);
        }
        finally
        {
            release.Set();
            await barrier.WaitAsync(token);
        }
        foreach (var command in commands)
        {
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => command);
        }
        var after = runtime.Store.ReadSnapshot("c")!;
        Assert.Equal(before.Messages, after.Messages);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.MessageSelections, after.MessageSelections);
    }

    [Fact]
    public async Task AdmittedRemoteRecompactOutlivesTheRequest()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var provider = new Provider();
        using var http = new HttpClient(provider);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var config = new OpenAiChatConfiguration(new Uri("https://test.invalid"), "model");
        SqliteConversationSyncTests.Send(runtime.Store, "c", "first");
        await (await runtime.CompactAsync("c", config, token: token))!.Completion.WaitAsync(token);
        var before = runtime.Store.ReadSnapshot("c")!;
        var marker = Assert.Single(before.Messages, row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        var target = new RemoteCompactTarget(marker, ChatPath.GraphRevision(before), request.Token.ThrowIfCancellationRequested);
        provider.Hold = true;
        var run = await ExecutionRun.RequireAdmissionAsync(
            await runtime.Compaction.RecompactRemoteAsync(target, config, request.Token), token);
        await provider.Entered.Task.WaitAsync(token);
        await request.CancelAsync();
        provider.Release.SetResult();
        Assert.Equal(RunStatus.Completed, (await run.Completion.WaitAsync(token)).Status);
        var replacement = Assert.Single(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Id == marker.Id);
        Assert.Equal(run.Identity.RunId, replacement.RunId);
        Assert.NotEqual(marker.RunId, replacement.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryKeepsReadOnlySiblingPositionsUntilStopRenewsTheExactRevision(bool compact)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var provider = new Provider();
        using var http = new HttpClient(provider);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var model = new DesktopModelReference("Fixture", "m");
        runtime.SaveProvider(new(model.Provider, ProviderProtocol.OpenAiChat, "https://test.invalid", false, [model.Model]));
        runtime.SetEnabledModels([model]);
        var config = runtime.ReadChatModels(model.Prefixed).Configuration!;
        using var session = new FiloSession(runtime);
        async Task<JsonElement> Dispatch(object command, Func<bool>? access = null) => JsonSerializer.SerializeToElement(
            await session.DispatchAsync(JsonSerializer.SerializeToElement(command), token, access), JsonSerializerOptions.Web);
        async Task<JsonElement[]> Rows() => (await Dispatch(new { op = "page", id = "c" }))
            .GetProperty("messages").EnumerateArray().ToArray();
        static JsonElement Grant(JsonElement row) => row.GetProperty("actions");
        Task<JsonElement> Act(JsonElement row, string action, Func<bool>? access = null) =>
            Dispatch(new { op = "message-action", id = "c", action,
                messageId = Grant(row).GetProperty("messageId").GetString(),
                revision = Grant(row).GetProperty("revision").GetString() }, access);
        async Task Idle()
        {
            while (runtime.ReadGeneratingConversations().Contains("c")) await Task.Delay(10, token);
        }

        await (await runtime.SendAsync("c", "first", config, token: token))!.Completion.WaitAsync(token);
        var original = (await Rows())[^1];
        Assert.True(Grant(original).GetProperty("regenerate").GetBoolean());
        Assert.True((await Act(original, "regenerate")).GetProperty("accepted").GetBoolean());
        await Idle();
        var sibling = (await Rows())[^1];
        var id = sibling.GetProperty("id").GetString();
        Assert.Equal(2, Grant(sibling).GetProperty("branchCount").GetInt32());

        provider.Hold = true;
        var running = compact ? await runtime.CompactAsync("c", config, token: token)
            : await runtime.SendAsync("c", "second", config, token: token);
        Assert.NotNull(running);
        await provider.Entered.Task.WaitAsync(token);
        var page = await Dispatch(new { op = "page", id = "c" });
        Assert.Equal(compact, page.GetProperty("runtime").GetProperty("compacting").GetBoolean());
        var liveRows = page.GetProperty("messages").EnumerateArray().ToArray();
        if (compact) Assert.Equal(JsonValueKind.Null, Grant(liveRows[^1]).ValueKind);
        var live = liveRows.Single(row => row.GetProperty("id").GetString() == id);
        Assert.Equal(2, Grant(live).GetProperty("branchCount").GetInt32());
        Assert.Equal(Grant(sibling).GetProperty("branchIndex").GetInt32(), Grant(live).GetProperty("branchIndex").GetInt32());
        Assert.Empty(Grant(live).GetProperty("revision").GetString()!);
        foreach (string key in new[] { "regenerate", "fork", "delete", "edit", "forkConversation" })
            Assert.False(Grant(live).GetProperty(key).GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(live, "previous"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(sibling, "regenerate"));
        await Dispatch(new { op = "stop", id = "c", turnId = running.Identity.RunId });
        await running.Completion.WaitAsync(token);
        await Idle();
        provider.Hold = false;

        var stopped = await Rows();
        var history = stopped.Single(row => row.GetProperty("id").GetString() == id);
        Assert.True(Grant(history).GetProperty("regenerate").GetBoolean());
        Assert.NotEqual(Grant(sibling).GetProperty("revision").GetString(), Grant(history).GetProperty("revision").GetString());
        Assert.True(Grant(stopped[^1]).GetProperty("regenerate").GetBoolean());
        if (compact)
        {
            var marker = stopped[^1];
            Assert.True(Grant(marker).GetProperty("delete").GetBoolean());
            Assert.False(Grant(marker).GetProperty("fork").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Act(marker, "fork"));
            int approvals = 0;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Act(marker, "regenerate", () => ++approvals < 3));
            var replacement = await Act(marker, "regenerate");
            await Idle();
            var renewed = (await Rows())[^1];
            Assert.Equal(marker.GetProperty("id").GetString(), renewed.GetProperty("id").GetString());
            Assert.NotEqual(marker.GetProperty("turnId").GetString(), renewed.GetProperty("turnId").GetString());
            Assert.Equal(replacement.GetProperty("turnId").GetString(), renewed.GetProperty("turnId").GetString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Act(marker, "delete"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Act(marker, "regenerate"));
            await (await runtime.SendAsync("c", "suffix", config, token: token))!.Completion.WaitAsync(token);
            await Idle();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Act(renewed, "delete"));
            var beforeDelete = await Rows();
            var current = beforeDelete[^3];
            runtime.SetEnabledModels([]);
            var noModel = (await Rows())[^3];
            Assert.False(Grant(noModel).GetProperty("regenerate").GetBoolean());
            Assert.True(Grant(noModel).GetProperty("delete").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Act(current, "regenerate"));
            approvals = 0;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Act(noModel, "delete", () => ++approvals < 3));
            Assert.True((await Act(noModel, "delete")).GetProperty("accepted").GetBoolean());
            static string Key(JsonElement row) => row.GetProperty("id").GetString()!;
            Assert.Equal(beforeDelete.Select(Key).Where(key => key != Key(marker)), (await Rows()).Select(Key));
            runtime.SetEnabledModels([model]);
            history = (await Rows()).Single(row => Key(row) == id);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(live, "previous"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(sibling, "regenerate"));
        int checks = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Act(history, "regenerate", () => ++checks == 1));
        Assert.Empty(runtime.ReadGeneratingConversations());
        Assert.True((await Act(history, "regenerate")).GetProperty("accepted").GetBoolean());
        await Idle();
        var latest = (await Rows())[^1];
        Assert.Equal(3, Grant(latest).GetProperty("branchCount").GetInt32());
        runtime.SetEnabledModels([]);
        var missing = (await Rows())[^1];
        Assert.False(Grant(missing).GetProperty("regenerate").GetBoolean());
        Assert.True(Grant(missing).GetProperty("fork").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Act(latest, "regenerate"));
    }
}
