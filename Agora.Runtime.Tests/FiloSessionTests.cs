using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloSessionTests
{
    [Fact]
    public async Task RemovedIntegrationCannotRunAnAlreadyQueuedMutation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        using var session = new FiloSession(runtime);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static JsonElement Rename(string title) => JsonSerializer.SerializeToElement(new { op = "rename", id = "c", title });
        var first = Task.Run(() => session.DispatchAsync(Rename("Allowed"), token, () =>
        {
            entered.SetResult();
            release.Wait(token);
            return true;
        }), token);
        bool enabled = true;
        Task<object> stale;
        try
        {
            await entered.Task.WaitAsync(token);
            stale = session.DispatchAsync(Rename("Stale"), token, () => Volatile.Read(ref enabled));
            Assert.False(stale.IsCompleted);
            Volatile.Write(ref enabled, false);
        }
        finally { release.Set(); }
        await first.WaitAsync(token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stale);
        Assert.Equal("Allowed", runtime.Store.ReadChatHeader("c")!.Title);
    }

    [Fact]
    public async Task RemoteCatalogHidesPlaceholdersWithoutChangingDirectAccessOrLocalTitles()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using (var raw = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, """
                WITH RECURSIVE ids(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM ids WHERE n<51)
                INSERT INTO conversations (id,title,last_updated,data_changed_at,unread,payload)
                SELECT 'draft-'||n, 'Draft', n,n,0,'{}' FROM ids
                """);
        using var session = new FiloSession(runtime);
        async Task<JsonElement> Catalog() => JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "list" }), token), JsonSerializerOptions.Web);

        Assert.Equal(51, runtime.ReadChatCatalog().Count);
        var list = await Catalog();
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, list.GetProperty("nextCursor").ValueKind);
        Assert.NotNull(runtime.Store.ReadSnapshot("draft-1"));
        await using var provider = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        runtime.SaveProvider(new("Test", ProviderProtocol.OpenAiChat, provider.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Test", "a")]);
        var model = runtime.ReadChatModels("Test:a");
        await (await runtime.SendAsync("draft-1", "hello", model.Configuration!, token: token))!.Completion.WaitAsync(token);
        var saved = runtime.Store.ReadSnapshot("draft-1")!.Conversation;
        runtime.Store.RenameConversation(saved, "New Chat", saved.LastUpdated + 1);
        list = await Catalog();
        Assert.Empty(list.GetProperty("sessions").EnumerateArray());
        Assert.Empty(list.GetProperty("statuses").EnumerateArray());
        Assert.Equal("New Chat", runtime.ReadChatCatalog().Single(row => row.Id == "draft-1").Title);
        var direct = JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id = "draft-1" }), token), JsonSerializerOptions.Web);
        Assert.NotEmpty(direct.GetProperty("messages").EnumerateArray());
        var placeholder = runtime.Store.ReadChatHeader("draft-1")!;
        runtime.Store.RenameConversation(placeholder, "New Chat design", placeholder.LastUpdated + 1);
        list = await Catalog();
        var item = Assert.Single(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal("New Chat design", item.GetProperty("title").GetString());
        Assert.Equal("draft-1", item.GetProperty("id").GetString());
        Assert.Single(list.GetProperty("statuses").EnumerateArray());
        Assert.Equal(51, runtime.ReadChatCatalog().Count);
    }

    [Fact]
    public async Task RemoteCatalogPagesOnlyNamedVisibleSessionsAndRealProgress()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var session = new FiloSession(runtime);
        using (var raw = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, """
                CREATE TEMP TABLE cases(id TEXT, title TEXT, kind TEXT);
                INSERT INTO cases VALUES
                    ('raw', ' raw ', 'visible'), ('space', char(9,32,160), 'visible'),
                    ('english', ' NEW '||char(9)||' cHAT ', 'visible'),
                    ('zh', '新对话', 'visible'), ('zh-Hant', '新對話', 'visible'),
                    ('es', 'Nuevo chat', 'visible'), ('fr', 'Nouvelle discussion', 'visible'),
                    ('de', 'Neuer Chat', 'visible'), ('ru', 'Новый чат', 'visible'),
                    ('pt', 'Nova conversa', 'visible'), ('ja', '新しいチャット', 'visible'),
                    ('ko', '새 채팅', 'visible'), ('pl', 'Nowa rozmowa', 'visible'),
                    ('ar', 'محادثة جديدة', 'visible'), ('vi', 'Trò chuyện mới', 'visible'),
                    ('tools', 'Tool history', 'protocol'), ('results', 'Result history', 'protocol'),
                    ('embedded', 'Legacy result', 'protocol'),
                    ('opening', 'Pending', 'empty'), ('running', 'Working', 'progress'),
                    ('hidden-live', 'New Chat', 'progress'), ('specific', 'New Chat 2', 'visible'),
                    ('photo', 'Photo only', 'image'), ('agent', 'Researcher', 'agent');
                WITH RECURSIVE ids(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM ids WHERE n<211)
                INSERT INTO cases SELECT printf('draft%03d',n), 'New Chat', 'visible' FROM ids;
                WITH RECURSIVE ids(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM ids WHERE n<57)
                INSERT INTO cases SELECT printf('z%02d',n),'Title '||n,'visible' FROM ids;
                INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
                    SELECT id,title,1,1,0,CASE kind WHEN 'agent' THEN '{"origin":"subagent","parentConversationId":"specific"}'
                        ELSE '{}' END FROM cases;
                INSERT INTO runs SELECT 'r-'||id,id,NULL,2,0,1,1,NULL,2,0,NULL,'{}'
                    FROM cases WHERE kind NOT IN ('empty','progress');
                INSERT INTO runs SELECT 'r-'||id,id,NULL,0,0,1,CASE WHEN kind='progress' THEN 2 ELSE 1 END,
                    NULL,NULL,NULL,1,'{}' FROM cases WHERE kind IN ('empty','progress');
                INSERT INTO messages SELECT CASE id WHEN 'tools' THEN 'tool_1' WHEN 'results' THEN 'result_1'
                        ELSE 'm-'||id END,id,NULL,'r-'||id,0,NULL,0,4,1,NULL,
                    CASE WHEN id='embedded' THEN '{"segments":[{"toolResult":null}]}'
                         WHEN kind='image' THEN '{"images":["private.jpg"]}' ELSE '{"text":"visible"}' END
                    FROM cases WHERE kind NOT IN ('empty','progress');
                """);
        async Task<JsonElement> Catalog(string? cursor) => JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "list", cursor }), token), JsonSerializerOptions.Web);
        static string[] Ids(JsonElement page, string key) =>
            page.GetProperty(key).EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
        var first = await Catalog(null);
        var expected = new[] { "agent", "photo", "running", "specific" }
            .Concat(Enumerable.Range(1, 57).Select(n => $"z{n:00}")).ToArray();
        Assert.Equal(expected.Take(50), Ids(first, "sessions"));
        Assert.Equal(Ids(first, "sessions"), Ids(first, "statuses"));
        Assert.Equal(expected[50], first.GetProperty("nextCursor").GetString());
        var last = await Catalog(expected[50]);
        Assert.Equal(expected.Skip(50), Ids(last, "sessions"));
        Assert.Equal(Ids(last, "sessions"), Ids(last, "statuses"));
        Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
        var agent = first.GetProperty("sessions")[0];
        Assert.Equal("specific", agent.GetProperty("parentId").GetString());
        Assert.Equal("active", first.GetProperty("statuses")[2].GetProperty("status").GetString());
        Assert.Equal(292, runtime.ReadChatCatalog().Count);
        Assert.NotNull(runtime.Store.ReadSnapshot("tools"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog("missing"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog("draft002"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog("embedded"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            runtime.ReadRemoteSessions(cancelled.Token, new(51, null, new HashSet<string>())));

        using (var raw = SqliteStorageSchemaTests.Open(runtime.Paths.Database))
            SqliteStorageSchemaTests.Sql(raw, "UPDATE conversations SET title='New Chat'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Catalog(expected[50]));
        var hidden = await Catalog(null);
        Assert.Empty(Ids(hidden, "sessions"));
        Assert.Empty(Ids(hidden, "statuses"));
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("nextCursor").ValueKind);
        Assert.Equal(292, runtime.ReadChatCatalog().Count);
    }

    [Fact]
    public async Task MessageInfoRoundTripsTheOriginalDisplayLabelAndReportedUsageOnlyOnce()
    {
        var token = TestContext.Current.CancellationToken;
        await using var provider = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"think\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":200,\"prompt_cache_hit_tokens\":50,\"completion_tokens\":100,\"total_tokens\":300,\"extra\":\"must-not-export\"}}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, provider.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        var model = runtime.ReadChatModels("Relay:a");
        await (await runtime.SendAsync("c", "question", model.Configuration!, token: token))!.Completion.WaitAsync(token);
        using var session = new FiloSession(runtime);
        var page = JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id = "c" }), token), JsonSerializerOptions.Web);
        var rows = page.GetProperty("messages").EnumerateArray().ToArray();
        Assert.True(rows.Length >= 3);
        Assert.All(rows[..^1], row => Assert.Equal(JsonValueKind.Null, row.GetProperty("tokenUsage").ValueKind));
        var last = rows[^1];
        Assert.Equal(model.Selected!.Label, last.GetProperty("modelName").GetString());
        var usage = last.GetProperty("tokenUsage");
        Assert.Equal(300, usage.GetProperty("totalTokenCount").GetInt32());
        Assert.Equal(200, usage.GetProperty("inputTokenCount").GetInt32());
        Assert.Equal(50, usage.GetProperty("cachedInputTokenCount").GetInt32());
        Assert.Equal(100, usage.GetProperty("outputTokenCount").GetInt32());
        Assert.DoesNotContain("must-not-export", page.GetRawText());
        Assert.DoesNotContain(provider.Endpoint.Host, page.GetRawText());
    }

    [Fact]
    public void MessageInfoPreservesUnknownValuesAndObservedTiming()
    {
        Assert.Null(ProviderTokenUsage.FromPersisted(JsonSerializer.SerializeToElement(new { tokenCount = 0, generationDurationMs = 800 })));
        var usage = ProviderTokenUsage.FromPersisted(JsonSerializer.SerializeToElement(new
            { tokenCount = 300, cachedInputTokenCount = 0, outputTokenCount = 100, generationDurationMs = 2000, reasoningTokenCount = -3 }));
        Assert.NotNull(usage);
        Assert.Null(usage.InputTokenCount);
        Assert.Null(usage.ReasoningTokenCount);
        Assert.Equal(0, usage.CachedInputTokenCount);
        Assert.Equal(2000, usage.GenerationDurationMs);
    }

    [Fact]
    public async Task CreationCannotBeReplayedByAReconnectedWorker()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
            replied.TrySetResult();
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        var command = JsonSerializer.SerializeToElement(new { op = "create", clientId = "draft", text = "hello", model = "Relay:a" });
        using (var initial = new FiloSession(runtime))
            await initial.DispatchAsync(command, token);
        using var next = new FiloSession(runtime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(command, token));
        var row = Assert.Single(runtime.ReadChatCatalog());
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "send", id = row.Id, clientId = "draft", text = "hello" }), token));
        await next.DispatchAsync(JsonSerializer.SerializeToElement(new { op = "rename", id = row.Id, title = "Renamed" }), token);
        Assert.Equal("Renamed", Assert.Single(runtime.ReadChatCatalog()).Title);
        // Dispatch acknowledges admission. Let the original request reach the
        // provider and finish writing its response before tearing down the host.
        Assert.Contains("hello", (await server.NextRequestAsync(token)).Body);
        await replied.Task.WaitAsync(token);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task QueuedInputsKeepDistinctClientReceiptsAcrossReconnectAndBatchedAdmission()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await release.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        JsonElement Send(string id, string client) => JsonSerializer.SerializeToElement(new { op = "send", id, clientId = client, text = "same content" });
        string id, turn;
        List<string> identities = [];
        using (var initial = new FiloSession(runtime))
        using (var connection = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var started = await initial.DispatchAsync(JsonSerializer.SerializeToElement(
                new { op = "create", clientId = "first", text = "hello", model = "Relay:a" }), connection.Token);
            turn = JsonSerializer.SerializeToElement(started, JsonSerializerOptions.Web).GetProperty("turnId").GetString()!;
            await server.NextRequestAsync(token);
            id = Assert.Single(runtime.ReadChatCatalog()).Id;
            runtime.WriteComposerText(id, "ongoing draft");
            foreach (var client in new[] { "second", "third" })
            {
                var receipt = JsonSerializer.SerializeToElement(await initial.DispatchAsync(Send(id, client), connection.Token), JsonSerializerOptions.Web);
                Assert.Equal(client, receipt.GetProperty("clientId").GetString());
                Assert.Equal("submitted_observed", receipt.GetProperty("kind").GetString());
                Assert.Equal("submitted", receipt.GetProperty("state").GetString());
                Assert.Equal("", receipt.GetProperty("turnId").GetString());
                Assert.False(string.IsNullOrEmpty(receipt.GetProperty("messageId").GetString()));
                identities.Add(receipt.GetProperty("messageId").GetString()!);
            }
            await connection.CancelAsync();
        }
        using var next = new FiloSession(runtime);
        async Task<JsonElement> Page() => JsonSerializer.SerializeToElement(await next.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id }), token), JsonSerializerOptions.Web);
        try
        {
            var snapshot = await Page();
            Assert.Equal(turn, snapshot.GetProperty("runtime").GetProperty("activeTurnId").GetString());
            var pending = snapshot.GetProperty("queued");
            Assert.NotEqual(identities[0], identities[1]);
            Assert.Equal(identities, pending.EnumerateArray().Select(q => q.GetProperty("id").GetString()));
            Assert.Equal(new[] { "second", "third" }, pending.EnumerateArray().Select(q => q.GetProperty("clientId").GetString()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(Send(id, "second"), token));
            Assert.Single(runtime.ReadGeneratingConversations());
        }
        finally { release.TrySetResult(); }
        var request = await server.NextRequestAsync(token);
        Assert.Contains("same content", request.Body);
        var page = await Page();
        Assert.Empty(page.GetProperty("queued").EnumerateArray());
        Assert.Equal(new[] { "first", "second", "third" }, page.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "user").Select(m => m.GetProperty("clientId").GetString()));
        Assert.Equal("ongoing draft", runtime.ReadComposerDraft(id).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.DispatchAsync(Send(id, "third"), token));
    }

    [Fact]
    public async Task RemoteReadsTheOriginalChatAndCannotStopAReplacementRun()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await release.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.Null(FiloRemoteServer.TryStart(runtime));
        using var session = new FiloSession(runtime);
        var model = new OpenAiChatConfiguration(server.Endpoint, "qwen3.8-max");
        var turn = (await runtime.Filo.SendAsync(new("c", "hello", "client", model, false), token)).Run!.Identity.RunId;
        try
        {
            await server.NextRequestAsync(token);
            var page = JsonSerializer.SerializeToElement(await session.DispatchAsync(
                JsonSerializer.SerializeToElement(new { op = "page", id = "c" }), token), JsonSerializerOptions.Web);
            Assert.Equal(turn, page.GetProperty("runtime").GetProperty("activeTurnId").GetString());
            var message = page.GetProperty("messages")[0];
            Assert.Equal("hello", message.GetProperty("text").GetString());
            Assert.Equal("client", message.GetProperty("clientId").GetString());
            Assert.Null(await runtime.Host.OpenConversation("c").StopExpectedAsync("other", token));
            Assert.True(runtime.ReadGeneratingConversations().Contains("c"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(
                JsonSerializer.SerializeToElement(new { op = "page", id = "missing" }), token));
        }
        finally { release.TrySetResult(); }
    }
}
