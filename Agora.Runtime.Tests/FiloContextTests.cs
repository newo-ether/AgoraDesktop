using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloContextTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly OpenAiChatConfiguration Model = new(new("https://example.invalid/"), "Fixture:model");
    private static ContextUsage Sample(int n) => new(4096, 1, 2, n, 90, true);
    private static ChatPath PathFor(string run = "r", string branch = "left", int pass = 0, bool live = true,
        StoredMessageStatus compact = StoredMessageStatus.Success, string summary = "summary", string settings = "{}")
    {
        var chat = new StoredConversation("c", "fixture", "Fixture:model", 1, 1, payload: new(settings));
        var turn = live ? new StoredRun(run, "c", null, RunStatus.Active, pass, 1, 2)
            : new StoredRun(run, "c", null, RunStatus.Completed, pass, 1, 2, endedAt: 3, endReason: RunEndReason.ModelCompleted);
        StoredMessage Row(string id, string? parent, int sequence, StoredMessageStatus status, string text) =>
            new(id, "c", parent, run, sequence, StoredMessageRole.Model, status, 1,
                payload: new(JsonSerializer.Serialize(new { text })));
        var state = live ? StoredMessageStatus.Sending : StoredMessageStatus.Success;
        return new(new(chat, [turn],
            [Row("compact_summary", null, 0, compact, summary), Row("left", "compact_summary", 1, state, "left"),
                Row("right", "compact_summary", 2, state, "right")],
            [new("compact_summary", branch)], []));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADelayedGraphReadCannotReplaceTheLatestPageSample(bool invalidateViaSettings)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Fixture", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["a", "b"]));
        runtime.SetProviderKey("Fixture", "synthetic");
        runtime.SetEnabledModels([new("Fixture", "a"), new("Fixture", "b")]);
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        runtime.Store.SetConversationModel("c", runtime.Store.ReadChatHeader("c")!.ModelId, "Fixture:a", 1);
        using var session = new FiloSession(runtime);
        using var release = new ManualResetEventSlim();
        var captured = Signal();
        var delayed = Task.Run(() => session.PageAsync("c", null, token, id =>
        {
            var old = runtime.Store.ReadSnapshot(id);
            captured.SetResult();
            release.Wait(token);
            return old;
        }), token);
        static JsonElement State(object page) => JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web).GetProperty("runtime");
        var command = JsonSerializer.SerializeToElement(new { op = "page", id = "c" });
        JsonElement current;
        try
        {
            await captured.Task.WaitAsync(token);
            if (invalidateViaSettings)
                await session.DispatchAsync(JsonSerializer.SerializeToElement(new { op = "settings", id = "c", model = "Fixture:b" }), token);
            else runtime.Store.SetConversationModel("c", "Fixture:a", "Fixture:b", 2);
            current = State(await session.DispatchAsync(command, token));
            Assert.Equal("Fixture:b", current.GetProperty("model").GetString());
            Assert.True(current.GetProperty("contextTokens").GetInt64() > 0);
        }
        finally { release.Set(); }
        var stale = State(await delayed.WaitAsync(token));
        Assert.Equal("Fixture:a", stale.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, stale.GetProperty("contextTokens").ValueKind);
        Assert.Equal(current.GetProperty("contextTokens").GetInt64(),
            State(await session.DispatchAsync(command, token)).GetProperty("contextTokens").GetInt64());
    }

    [Fact]
    public async Task StreamingProjectionUsesThePatchedGraphAtNativeCadence()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        long clock = 0;
        int prices = 0;
        var samples = new FiloContextSamples(() => clock);
        var original = PathFor();
        var update = new StreamingCheckpointUpdate("c", "left", StoredMessageStatus.Sending,
            new(JsonSerializer.Serialize(new { text = new string('x', 4000) })));
        var patched = original.Patch(update, out _)!;
        Task<ContextUsage?> Read(ChatPath path) => samples.ReadAsync("c", samples.Begin("c"),
            FiloContextScope.Capture(path, Model, true, runtime.Settings.Read()), () =>
            {
                prices++;
                return runtime.EstimateContextAsync("c", Model, token, path.Graph);
            }, token);
        var first = await Read(original);
        Assert.NotNull(first);
        clock = 499;
        Assert.Equal(first, await Read(patched));
        Assert.Equal(1, prices);
        clock = 500;
        var next = await Read(patched);
        Assert.NotNull(next);
        Assert.True(next.MessageTokens > first.MessageTokens);
        Assert.Equal(await runtime.EstimateContextAsync("c", Model, token, patched.Graph), next);
        Assert.Equal(2, prices);
        runtime.Settings.Update(root => root["contextCompactThresholdPercent"] = 64);
        Assert.Equal(64, (await Read(patched))!.CompactThresholdPercent);
        Assert.Equal(3, prices);
    }

    [Fact]
    public async Task BoundariesChangeImmediatelyButTerminalPagesReuseTheExactSample()
    {
        var token = TestContext.Current.CancellationToken;
        long now = 0;
        var samples = new FiloContextSamples(() => now);
        int prices = 0;
        async Task<int> Read(ChatPath path, bool live = true, OpenAiChatConfiguration? model = null)
        {
            var scope = FiloContextScope.Capture(path, model ?? Model, live, JsonObjectPayload.Empty);
            return (await samples.ReadAsync("c", samples.Begin("c"), scope, () => Task.FromResult(Sample(++prices)), token))!.MessageTokens;
        }
        Assert.Equal(1, await Read(PathFor(compact: StoredMessageStatus.Sending)));
        Assert.Equal(2, await Read(PathFor()));
        Assert.Equal(3, await Read(PathFor(summary: "replaced")));
        Assert.Equal(4, await Read(PathFor()));
        Assert.Equal(5, await Read(PathFor(branch: "right")));
        Assert.Equal(6, await Read(PathFor(branch: "right", run: "new-turn")));
        Assert.Equal(7, await Read(PathFor(branch: "right", run: "new-turn", pass: 1)));
        Assert.Equal(8, await Read(PathFor(branch: "right", run: "new-turn", pass: 1, live: false), false));
        Assert.Equal(9, await Read(PathFor(live: false), false));
        Assert.Equal(10, await Read(PathFor(live: false), false, new(Model.Endpoint, "fixture-other")));
        var final = PathFor(live: false, settings: """{"contextWindow":16000}""");
        Assert.Equal(11, await Read(final, false));
        Assert.Equal(12, await Read(PathFor(live: false), false));
        now = 29999;
        Assert.Equal(12, await Read(PathFor(live: false), false));
        now++;
        Assert.Equal(13, await Read(PathFor(live: false), false));
    }

    [Fact]
    public async Task OlderPageAndEarlierComputationCannotPublishOverNewerTurn()
    {
        var token = TestContext.Current.CancellationToken;
        var old = FiloContextScope.Capture(PathFor(), Model, true, JsonObjectPayload.Empty);
        var next = FiloContextScope.Capture(PathFor("new"), Model, true, JsonObjectPayload.Empty);
        long now = 0;
        var samples = new FiloContextSamples(() => now);
        var release = new TaskCompletionSource<ContextUsage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = samples.Begin("c");
        var first = samples.ReadAsync("c", samples.Begin("c"), old, () => release.Task, token);
        Assert.False(first.IsCompleted);
        var current = await samples.ReadAsync("c", samples.Begin("c"), next, () => Task.FromResult(Sample(2)), token);
        release.SetResult(Sample(1));
        Assert.Equal(Sample(1), await first);
        Assert.Equal(Sample(2), current);
        Assert.Null(await samples.ReadAsync("c", delayed, old, () => Task.FromResult(Sample(3)), token));
        var slowSameTurn = samples.Begin("c");
        Assert.Equal(current, await samples.ReadAsync("c", samples.Begin("c"), next, () => Task.FromResult(Sample(4)), token));
        now = 600;
        Assert.Equal(current, await samples.ReadAsync("c", slowSameTurn, next, () => Task.FromResult(Sample(5)), token));
        Assert.Equal(Sample(6), await samples.ReadAsync("c", samples.Begin("c"), next, () => Task.FromResult(Sample(6)), token));
        var removed = samples.Begin("c");
        samples.Remove("c");
        Assert.Equal(Sample(7), await samples.ReadAsync("c", samples.Begin("c"), next, () => Task.FromResult(Sample(7)), token));
        Assert.Null(await samples.ReadAsync("c", removed, next, () => Task.FromResult(Sample(8)), token));
    }

    [Fact]
    public async Task ConcurrentReadersShareWorkAndCancellationDoesNotPoisonTheNextPage()
    {
        var token = TestContext.Current.CancellationToken;
        var scope = FiloContextScope.Capture(PathFor(), Model, true, JsonObjectPayload.Empty);
        var samples = new FiloContextSamples(() => 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var release = new TaskCompletionSource<ContextUsage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = samples.ReadAsync("c", samples.Begin("c"), scope, () => release.Task.WaitAsync(stop.Token), stop.Token);
        int prices = 0;
        Task<ContextUsage?> Read() =>
            samples.ReadAsync("c", samples.Begin("c"), scope, () => Task.FromResult(Sample(++prices)), token);
        var waiter = Read();
        var other = Read();
        Assert.False(waiter.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        Assert.Equal(Sample(1), await waiter.WaitAsync(token));
        Assert.Equal(Sample(1), await other.WaitAsync(token));
        Assert.Equal(Sample(1), await Read());
        Assert.Equal(1, prices);
        var pending = new[] { "a", "b", "d" }.Select(id =>
            samples.ReadAsync(id, samples.Begin(id), scope, () => { Interlocked.Increment(ref prices); return release.Task; }, token)).ToArray();
        Assert.Equal(3, prices);
        release.SetResult(Sample(4));
        await Task.WhenAll(pending).WaitAsync(token);
        Assert.Equal(4, prices);
    }

    [Fact]
    public async Task UnavailableProjectionRecoversAndTheOldestSampleAloneIsEvicted()
    {
        var token = TestContext.Current.CancellationToken;
        long now = 0;
        var samples = new FiloContextSamples(() => now);
        var scope = FiloContextScope.Capture(PathFor(live: false), Model, false, JsonObjectPayload.Empty);
        int prices = 0;
        Task<ContextUsage?> Read(string id) => samples.ReadAsync(id, samples.Begin(id), scope,
            () => Task.FromResult(Sample(++prices)), token);
        Assert.Null(await samples.ReadAsync("c", samples.Begin("c"), scope, () => throw new IOException(), token));
        now = 499;
        Assert.Null(await Read("c"));
        now++;
        Assert.Equal(Sample(1), await Read("c"));
        Assert.Null(await samples.ReadAsync("c", samples.Begin("c"), null, () => Task.FromResult(Sample(99)), token));
        Assert.Equal(Sample(2), await Read("c"));
        for (int i = 0; i < 31; i++) await Read("other-" + i);
        Assert.Equal(Sample(2), await Read("c"));
        await Read("one-more");
        Assert.Equal(Sample(2), await Read("c"));
        Assert.Equal(Sample(35), await Read("other-0"));
    }

    private sealed class CompactProvider : HttpMessageHandler
    {
        public readonly TaskCompletionSource Compact = Signal(), Resume = Signal(), Summary = Signal(), Finish = Signal();
        private int requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int number = Interlocked.Increment(ref requests);
            if (number == 3)
            {
                Compact.SetResult();
                await Summary.Task.WaitAsync(token);
            }
            if (number == 4)
            {
                Resume.SetResult();
                await Finish.Task.WaitAsync(token);
            }
            string answer = number == 3 ? "<context_summary>short</context_summary>" : "answer";
            var data = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = answer }, finish_reason = "stop" } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + data + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    [Fact]
    public async Task AutomaticCompactionIsReflectedWhileTheQueuedTurnIsStillRunning()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var provider = new CompactProvider();
        using var client = new HttpClient(provider);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client);
        runtime.SaveProvider(new("Fixture", ProviderProtocol.OpenAiChat, "https://example.invalid", false, ["model"]));
        runtime.SetProviderKey("Fixture", "synthetic");
        runtime.SetEnabledModels([new("Fixture", "model")]);
        var config = runtime.ReadChatModels("Fixture:model", true).Configuration!;
        foreach (string text in new[] { new string('a', 40000), "recent" })
            await (await runtime.SendAsync("c", text, config, token: token))!.Completion.WaitAsync(token);
        runtime.Settings.Update(root =>
        {
            root["contextCompactEnabled"] = true;
            root["contextTokenBudget"] = 4096;
            root["contextCompactRetainCount"] = 2;
        });
        using var session = new FiloSession(runtime);
        async Task<JsonElement> Page() => JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id = "c" }), token), JsonSerializerOptions.Web).GetProperty("runtime");
        try
        {
            Assert.True((await runtime.SendOrQueueAsync("c", "resume", config, token)).Queued);
            await provider.Compact.Task.WaitAsync(token);
            var before = await Page();
            Assert.True(before.GetProperty("compacting").GetBoolean());
            provider.Summary.SetResult();
            await provider.Resume.Task.WaitAsync(token);
            var after = await Page();
            Assert.Equal("active", after.GetProperty("status").GetString());
            Assert.False(after.GetProperty("compacting").GetBoolean());
            var statuses = JsonSerializer.SerializeToElement(await session.DispatchAsync(
                JsonSerializer.SerializeToElement(new { op = "statuses", ids = new[] { "c" } }), token), JsonSerializerOptions.Web);
            var row = Assert.Single(statuses.GetProperty("statuses").EnumerateArray());
            Assert.Equal(before.GetProperty("activeTurnId").GetString(), row.GetProperty("completedTurnId").GetString());
            Assert.Equal(after.GetProperty("activeTurnId").GetString(), row.GetProperty("activeTurnId").GetString());
            Assert.True(row.GetProperty("silentCompletion").GetBoolean());
            var graph = runtime.Store.ReadSnapshot("c")!;
            var expected = await runtime.EstimateContextAsync("c", config, token, new ChatPath(graph).Graph);
            Assert.True(expected.EstimatedTokens < before.GetProperty("contextTokens").GetInt64());
            Assert.Equal(expected.EstimatedTokens, after.GetProperty("contextTokens").GetInt64());
            Assert.Equal(expected.MessageTokens, after.GetProperty("contextBreakdown").GetProperty("messageTokens").GetInt32());
        }
        finally
        {
            provider.Summary.TrySetResult();
            provider.Finish.TrySetResult();
        }
    }
}
