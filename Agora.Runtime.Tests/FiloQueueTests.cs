using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloQueueTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly JsonObjectPayload Input = new("""{"text":"x"}""");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static JsonElement Remove(string? queueId, string id = "c") =>
        JsonSerializer.SerializeToElement(new { op = "queue-remove", id, queueId });

    private static async Task<JsonElement[]> Rows(FiloSession session)
    {
        var data = await session.DispatchAsync(JsonSerializer.SerializeToElement(new { op = "page", id = "c" }), Token);
        return JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web).GetProperty("queued").EnumerateArray().ToArray();
    }

    private static Task<SendReceipt> Enqueue(ConversationRuntime chat, JsonObjectPayload? input = null,
        Func<Task<PreparedGuidance?>>? prepare = null, VoiceAdmission? voice = null, string? client = null) =>
        chat.SendOrQueueBatchAsync(input ?? Input, (_, _, _) => throw new InvalidOperationException(), prepare, Token,
            voice: voice, remote: client == null ? null : new(client, true));

    private static async Task<ExecutionRun> HoldRun(ConversationRuntime chat, Task release)
    {
        var entered = Signal();
        var run = await chat.SendAsync(new DirectSendRequest("c", Input, "m"), async context =>
        {
            entered.SetResult();
            await release.WaitAsync(context.CancellationToken);
            return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, JsonObjectPayload.Empty);
        }, Token);
        await entered.Task.WaitAsync(Timeout, Token);
        return run!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimedInputRemainsVisibleUntilDurableAcceptanceOrRestoration(bool fail)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var finish = Signal();
        var previous = await HoldRun(chat, finish.Task);
        var claimed = Signal();
        var commit = Signal();
        var persisted = Signal();
        var settled = Signal();
        try
        {
            var message = await chat.SendOrQueueBatchAsync(Input, (value, _, _) => new(new("c", value, "m"),
                _ => Task.FromResult(new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted,
                    JsonObjectPayload.Empty))), null, Token, remote: new("client-a", true));
            chat.BeforeAdmissionCommit = () =>
            {
                claimed.TrySetResult();
                commit.Task.WaitAsync(Timeout, Token).GetAwaiter().GetResult();
                if (fail) throw new IOException("test admission rollback");
            };
            chat.AfterAdmissionCommit = () =>
            {
                persisted.TrySetResult();
                settled.Task.WaitAsync(Timeout, Token).GetAwaiter().GetResult();
            };
            finish.TrySetResult();
            await claimed.Task.WaitAsync(Timeout, Token);
            Assert.Empty(await chat.ReadQueueAsync());
            var pending = Assert.Single(await Rows(session));
            Assert.Equal(message.QueueId, pending.GetProperty("id").GetString());
            Assert.False(pending.GetProperty("removable").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(message.QueueId), Token));
            if (fail)
            {
                commit.TrySetResult();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
                deadline.CancelAfter(Timeout);
                while ((await chat.ReadQueueAsync().WaitAsync(deadline.Token)).Length == 0) await Task.Yield();
                var restored = Assert.Single(await Rows(session));
                Assert.Equal(message.QueueId, restored.GetProperty("id").GetString());
                Assert.True(restored.GetProperty("removable").GetBoolean());
                await session.DispatchAsync(Remove(message.QueueId), Token);
                return;
            }
            // Admission commits between the mailbox capture and the SQLite read.
            var page = await session.PageAsync("c", null, Token, id =>
            {
                commit.TrySetResult();
                persisted.Task.WaitAsync(Timeout, Token).GetAwaiter().GetResult();
                return runtime.Store.ReadSnapshot(id);
            });
            var json = JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web);
            Assert.Empty(json.GetProperty("queued").EnumerateArray());
            Assert.Single(json.GetProperty("messages").EnumerateArray(),
                row => row.GetProperty("clientId").GetString() == "client-a");
        }
        finally
        {
            finish.TrySetResult();
            commit.TrySetResult();
            settled.TrySetResult();
            await previous.Completion.WaitAsync(Timeout, Token);
        }
    }

    [Fact]
    public async Task SameTextAndAttachmentsUseOnlyTheQueueIdAndOnlyOneRemovalWins()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using (var raw = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, """INSERT INTO conversations VALUES('other','x','m',1,1,0,'{}')""");
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var finish = Signal();
        var run = await HoldRun(chat, finish.Task);
        var next = Signal();
        var releaseNext = Signal();
        try
        {
            var payload = new JsonObjectPayload("""{"text":"x","images":["a"]}""");
            var first = await Enqueue(chat, payload, client: "a");
            var second = await Enqueue(chat, payload, client: "b");
            var third = await chat.SendOrQueueAsync(Input, value => new DirectSendRequest("c", value, "m"), async context =>
            {
                next.SetResult();
                await releaseNext.Task.WaitAsync(context.CancellationToken);
                return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, JsonObjectPayload.Empty);
            }, Token);
            var rows = await Rows(session);
            Assert.Equal([first.QueueId, second.QueueId, third.QueueId], rows.Select(r => r.GetProperty("id").GetString()));
            Assert.All(rows, row => Assert.True(row.GetProperty("removable").GetBoolean()));
            Assert.Equal("b", rows[1].GetProperty("clientId").GetString());
            Assert.Equal(1, rows[1].GetProperty("attachmentCount").GetInt32());
            int published = 0;
            chat.QueueChanged += () => Interlocked.Increment(ref published);
            var id = second.QueueId!;
            foreach (var invalid in new[]
            {
                Remove(""), Remove(null), Remove(" "), Remove("b"), Remove(id, " "),
                JsonSerializer.SerializeToElement(new { op = "queue-remove", id = "c", queueId = 1 }),
                JsonSerializer.SerializeToElement(new { op = "queue-remove", id = "c", queueId = id, uploadIds = new[] { "x" } }),
                JsonSerializer.Deserialize<JsonElement>($$"""{"op":"queue-remove","id":"other","id":"c","queueId":"{{id}}"}""")
            })
                await Assert.ThrowsAsync<InvalidDataException>(() => session.DispatchAsync(invalid, Token));
            foreach (string other in new[] { "other", "missing" })
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(id, other), Token));
            int checks = 0;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                session.DispatchAsync(Remove(id), Token, () => ++checks == 1));
            Assert.Equal(0, published);
            async Task<bool> TryRemove()
            {
                try
                {
                    var result = await session.DispatchAsync(Remove(id), Token);
                    return JsonSerializer.SerializeToElement(result).GetProperty("accepted").GetBoolean();
                }
                catch (InvalidOperationException) { return false; }
            }
            var winners = await Task.WhenAll(TryRemove(), TryRemove());
            Assert.Single(winners, accepted => accepted);
            Assert.Equal(1, published);
            Assert.Equal([first.QueueId, third.QueueId], (await chat.ReadQueueAsync()).Select(item => item.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(id), Token));
            Assert.False(run.Completion.IsCompleted);
            await session.DispatchAsync(Remove(first.QueueId), Token);
            finish.TrySetResult();
            await next.Task.WaitAsync(Timeout, Token);
            Assert.Empty(await chat.ReadQueueAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(third.QueueId), Token));
            Assert.True(chat.HasActiveRun);
        }
        finally
        {
            finish.TrySetResult();
            releaseNext.TrySetResult();
            await run.Completion.WaitAsync(Timeout, Token);
        }
    }

    [Fact]
    public async Task VoiceAutomationAndAgentEntriesRemainOwnedByTheDesktop()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var finish = Signal();
        var run = await HoldRun(chat, finish.Task);
        try
        {
            var voice = new VoiceAdmission();
            var spoken = await Enqueue(chat, voice: voice);
            foreach (var source in new[] { MessageSource.Task, MessageSource.Loop, MessageSource.Subagent,
                MessageSource.AskUserAnswers([new("x", "y")]) })
                await Enqueue(chat, new JsonObjectPayload(JsonSerializer.Serialize(new { text = "x", source = MessageSource.Encode(source) })));
            await chat.InvokeAsync(() => chat.QueueAgentInput(Input, (_, _, _) => throw new InvalidOperationException(), null), Token);
            var row = Assert.Single(await Rows(session));
            Assert.Equal(spoken.QueueId, row.GetProperty("id").GetString());
            Assert.False(row.GetProperty("removable").GetBoolean());
            var original = await chat.ReadQueueAsync();
            Assert.Equal(6, original.Length);
            foreach (var item in original)
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(item.Id), Token));
            Assert.Equal(original, await chat.ReadQueueAsync());
            Assert.False(voice.Claim.Task.IsCompleted);
            foreach (var item in original) Assert.True(await chat.RemoveQueuedAsync(item.Id));
            Assert.Null(await voice.Claim.Task.WaitAsync(Timeout, Token));
            Assert.False(run.Completion.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
            await run.Completion.WaitAsync(Timeout, Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationGuardsOnlyItsExactItemAndIgnoresSupersededFailures(bool superseded)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var entered = Signal();
        var finish = Signal();
        var failed = Signal();
        var next = Signal();
        var release = Signal();
        chat.QueueChanged += () => { if (chat.PendingGuidanceError != null) failed.TrySetResult(); };
        try
        {
            var hidden = await Enqueue(chat, prepare: async () =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(Timeout, Token);
                throw new IOException();
            });
            await entered.Task.WaitAsync(Timeout, Token);
            Assert.Empty(await Rows(session));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(hidden.QueueId), Token));
            if (!superseded)
            {
                finish.TrySetResult();
                await failed.Task.WaitAsync(Timeout, Token);
                Assert.False(Assert.Single(await Rows(session)).GetProperty("removable").GetBoolean());
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(hidden.QueueId), Token));
                Assert.IsType<IOException>(chat.PendingGuidanceError);
            }
            var visible = await Enqueue(chat, prepare: async () =>
            {
                next.SetResult();
                await release.Task.WaitAsync(Timeout, Token);
                return null;
            });
            var stale = Remove(visible.QueueId);
            if (superseded) Assert.True(Assert.Single(await Rows(session)).GetProperty("removable").GetBoolean());
            finish.TrySetResult();
            await next.Task.WaitAsync(Timeout, Token);
            if (superseded)
            {
                Assert.False(failed.Task.IsCompleted);
                Assert.Null(chat.PendingGuidanceError);
            }
            Assert.True(await chat.RemoveQueuedAsync(hidden.QueueId!));
            var tail = await Enqueue(chat);
            var during = await Rows(session);
            Assert.False(during[0].GetProperty("removable").GetBoolean());
            Assert.True(during[1].GetProperty("removable").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(stale, Token));
            Assert.True(await chat.RemoveQueuedAsync(visible.QueueId!));
            Assert.True(Assert.Single(await Rows(session)).GetProperty("removable").GetBoolean());
            await session.DispatchAsync(Remove(tail.QueueId), Token);
            Assert.Empty(await chat.ReadQueueAsync());
        }
        finally
        {
            finish.TrySetResult();
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredInstallationOrServiceCannotRemoveAfterAMailboxWait(bool stopServices)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var finish = Signal();
        var run = await HoldRun(chat, finish.Task);
        using var release = new ManualResetEventSlim();
        try
        {
            var pending = await Enqueue(chat);
            var entered = Signal();
            var barrier = chat.InvokeAsync(() =>
            {
                entered.SetResult();
                return release.Wait(Timeout, Token);
            }, Token);
            await entered.Task.WaitAsync(Timeout, Token);
            Task<object> stale;
            using (var installation = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                stale = session.DispatchAsync(Remove(pending.QueueId), installation.Token);
                Assert.False(stale.IsCompleted);
                if (stopServices) await runtime.RemoteServices.CloseAsync().WaitAsync(Timeout, Token);
                else await installation.CancelAsync();
            }
            release.Set();
            Assert.True(await barrier.WaitAsync(Timeout, Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale);
            Assert.Equal(pending.QueueId, Assert.Single(await chat.ReadQueueAsync()).Id);
            Assert.False(run.Completion.IsCompleted);
            Assert.True(await chat.RemoveQueuedAsync(pending.QueueId!));
        }
        finally
        {
            release.Set();
            finish.TrySetResult();
            await run.Completion.WaitAsync(Timeout, Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HiddenAndTaskHeadersRefuseEvenARealQueueId(bool task)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using (var raw = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, task
                ? """UPDATE conversations SET payload='{"taskId":"t"}' WHERE id='c'"""
                : """
                    INSERT INTO sync_roots VALUES(printf('%064x',1),printf('%064x',2),'c');
                    INSERT INTO sync_recovery SELECT 'c',root FROM sync_roots;
                    """);
        using var session = new FiloSession(runtime);
        var chat = runtime.Host.OpenConversation("c");
        var release = Signal();
        try
        {
            await Enqueue(chat, prepare: async () => { await release.Task.WaitAsync(Timeout, Token); return null; });
            var pending = await Enqueue(chat);
            Assert.Equal(pending.QueueId, Assert.Single(await chat.ReadQueueAsync()).Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(Remove(pending.QueueId), Token));
            Assert.True(await chat.RemoveQueuedAsync(pending.QueueId!));
        }
        finally { release.TrySetResult(); }
    }
}
