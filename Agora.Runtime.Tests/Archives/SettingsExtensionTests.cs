using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SettingsExtensionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FootprintCountsManagedMediaOnceAndSeparatesToolAndReasoningBytes()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var source = Path.Combine(paths.Root, "sample.json");
        await File.WriteAllTextAsync(source, """
            [{"uuid":"c","name":"Sample","chat_messages":[{"uuid":"u","sender":"human","text":"Hello"},
              {"uuid":"a","sender":"assistant","text":"Answer"}]}]
            """, Token);
        using var prepared = await ExternalHistory.PrepareAsync(source, true, Path.Combine(paths.Root, "import"), Token);
        using var archive = new NativeArchive(prepared.Path, Token);
        await runtime.ImportArchiveAsync(archive, new(), Token);

        var directory = Directory.CreateDirectory(Path.Combine(paths.Root, "media"));
        string image = Path.Combine(directory.FullName, "image.png");
        string tool = Path.Combine(directory.FullName, "generated.png");
        string video = Path.Combine(directory.FullName, "video.mp4");
        await File.WriteAllBytesAsync(image, new byte[45], Token);
        await File.WriteAllBytesAsync(tool, new byte[32], Token);
        await File.WriteAllBytesAsync(video, new byte[99], Token);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET payload=$payload";
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new
        {
            text = "Hello", thoughts = "abc", embedding = new[] { 1, 2 }, images = new[] { image, source, image },
            segments = new[] { new { type = "tool", toolImages = new[] { new { path = tool } } } },
            attachmentMeta = JsonSerializer.Serialize(new { items = new[] { new { originalUri = video, type = "video" } } })
        }));
        Assert.Equal(2, command.ExecuteNonQuery());
        var row = Assert.Single(runtime.Store.ReadFootprints());
        Assert.Equal(176, row.Attachments);
        Assert.Equal(16, row.Text);
        Assert.True(row.Tools > 0);
        Assert.Equal(10, row.Embeddings);
        Assert.Equal(row.Attachments + row.Text + row.Tools + row.Embeddings + row.Metadata, row.Bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertHistoryPreservesBranchesAndStagesOnlyChats(bool claude)
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        string source = Path.Combine(paths.Root, "export.zip");
        using (var output = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            output.CreateEntry("../../ignored.exe");
            using var file = new StreamWriter(output.CreateEntry(claude ? "conversations.json" : "history/conversations-001.json").Open());
            await file.WriteAsync(claude ? """
                [{"uuid":"c","name":"branch","chat_messages":[
                  {"uuid":"a","text":"hello","sender":"human","attachments":[{"file_name":"a.txt","extracted_content":"extra"}]},
                  {"uuid":"b","parent_message_uuid":"a","sender":"assistant","content":[{"type":"text","text":"A"}]},
                  {"uuid":"d","parent_message_uuid":"a","sender":"assistant","text":"B"}]}]
                """ : """
                [{"id":"c","title":"branch","mapping":{
                  "a":{"message":{"author":{"role":"user"},"content":{"parts":["hello"]}}},
                  "skip":{"parent":"a","message":{"author":{"role":"tool"}}},
                  "b":{"parent":"skip","message":{"author":{"role":"assistant"},"content":{"parts":["A"]}}},
                  "d":{"parent":"a","message":{"author":{"role":"assistant"},"content":{"parts":["B"]}}}
                }}]
                """);
        }
        string work = Path.Combine(paths.Root, "import");
        using (var prepared = await ExternalHistory.PrepareAsync(source, claude, work, Token))
        {
            Assert.Equal(1, prepared.Conversations); Assert.Equal(3, prepared.Messages);
            using var archive = new NativeArchive(prepared.Path, Token);
            var result = await runtime.ImportArchiveAsync(archive, new(), Token);
            Assert.Equal(1, result.Conversations);
        }
        Assert.Empty(Directory.GetFiles(work));
        var entry = Assert.Single(runtime.Store.ReadFootprints());
        Assert.Equal(3, entry.Messages); Assert.True(entry.Bytes >= entry.Text);
        Assert.Equal("branch", entry.Chat.Title);
        var graph = runtime.Store.ReadSnapshot(entry.Chat.Id)!;
        var root = Assert.Single(graph.Messages, m => m.ParentId is null);
        if (claude) Assert.Contains("extra", root.Payload.Json);
        Assert.Equal(2, graph.Messages.Count(m => m.ParentId == root.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeleteConversationTreeAsync(
            new StoredConversation(entry.Chat.Id, "stale", null, 1, 1)));
        await runtime.DeleteConversationTreeAsync(entry.Chat);
        Assert.Empty(runtime.Store.ReadFootprints());
    }

    [Fact]
    public async Task RejectOtherFormatsAndCleanUp()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        var path = Path.Combine(paths.Root, "export.json");
        await File.WriteAllTextAsync(path, """[{"chat_messages":[]}]""", Token);
        var work = Path.Combine(paths.Root, "work");
        await Assert.ThrowsAsync<InvalidDataException>(() => ExternalHistory.PrepareAsync(path, false, work, Token));
        Assert.Empty(Directory.GetFiles(work));
    }

    [Fact]
    public void ImportCannotEnableNetworkOrVoiceOrForwardSecrets()
    {
        var portable = NativeSettingsArchive.Read(JsonDocument.Parse("""
            {"speechRecognitionEnabled":true,"textToSpeechEnabled":true,"proxyEnabled":true,"proxyHost":"example.test",
             "accessPastConversations":true, "proxyPassword":"secret","webUiEnabled":true,
             "speechRecognitionConfigs":[{"type":"LOCAL","id":"local"},{"id":"stt","name":"One","type":"CLOUD","apiKey":"secret"}],
             "textToSpeechConfigs":[{"type":"SYSTEM","id":"default","speed":1.25}]}
            """).RootElement);
        var state = new JsonObject();
        NativeSettingsArchive.Apply(state, portable, false, id => id);
        Assert.False(state["proxyEnabled"]!.GetValue<bool>());
        Assert.False(state["speechRecognitionEnabled"]!.GetValue<bool>());
        Assert.False(state["textToSpeechEnabled"]!.GetValue<bool>());
        Assert.False(state["accessPastConversations"]!.GetValue<bool>());
        Assert.Null(state["webUiEnabled"]);
        Assert.Single(state["speechRecognitionConfigs"]!.AsArray());
        Assert.DoesNotContain("secret", state.ToJsonString());
        Assert.DoesNotContain("secret", NativeSettingsArchive.Capture(state).Values.ToJsonString());
    }

    [Fact]
    public async Task UsagePreservesBucketsAcrossRestartAndUsesOnlyReportedInputForRates()
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        await using (var ledger = new UsageLedger(paths.Root))
        {
            var cached = JsonSerializer.SerializeToElement(new { prompt_tokens = 10, completion_tokens = 2, total_tokens = 12,
                prompt_tokens_details = new { cached_tokens = 4 } });
            var ordinary = JsonSerializer.SerializeToElement(new { prompt_tokens = 40, completion_tokens = 3, total_tokens = 43 });
            ledger.Record(UsageStats.FromResponse("a", cached, now.AddDays(-1)));
            ledger.Record(UsageStats.FromResponse("a", ordinary, now.AddDays(-1)));
            ledger.Record(UsageStats.FromResponse("b", ordinary, now.AddDays(-2)));
            ledger.Record(UsageStats.FromResponse("b", null, now.AddDays(-8)));
        }
        await using var reopened = new UsageLedger(paths.Root);
        var rows = reopened.Read();
        Assert.Equal(3, rows.Count);
        var stats = UsageStats.Calculate(rows, new(2026, 12, 17), 7, TimeZoneInfo.Utc);
        Assert.Equal(98, stats.Total); Assert.Equal(4, stats.Requests);
        Assert.Equal(2, stats.Streak); Assert.Equal(2, stats.Longest);
        Assert.Equal(.4, stats.HitRate); Assert.Equal(90, stats.Input);
        Assert.Equal(7, stats.Days.Length); Assert.Equal("a", stats.Models.First().Model);
        Assert.Equal(3, stats.Models.Sum(m => m.Requests));
    }

    [Fact]
    public async Task RetryCountsOnlyOneLogicalResponse()
    {
        var handler = new Retry();
        using var http = new HttpClient(handler);
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths, http))
        {
            var request = new OpenAiChatRequest(new Uri("https://example.test/"), JsonSerializer.SerializeToElement(new
                { model = "model", stream = true, messages = new[] { new { role = "user", content = "text" } } }));
            var client = runtime.MeteredClient();
            client.RetryWait = (_, _) => Task.CompletedTask;
            await foreach (var _ in client.StreamWithRetryAsync(_ => Task.FromResult(request), Token)) { }
        }
        Assert.Equal(2, handler.Count);
        await using var ledger = new UsageLedger(paths.Root);
        var row = Assert.Single(ledger.Read());
        Assert.Equal(1, row.Requests);
        Assert.Equal(15, row.Tokens);
    }

    [Fact]
    public async Task UpdateCheckHonorsOptOutAndRunsOnlyOncePerDay()
    {
        var handler = new ReleaseHandler();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Assert.True(runtime.DesktopAutoUpdate);
        runtime.Settings.Update(s => s["desktopAutoUpdateCheck"] = false);
        Assert.Null(await runtime.CheckDesktopUpdateIfDueAsync("1.0.0", Token));
        Assert.Equal(0, handler.Count);
        runtime.Settings.Update(s => s["desktopAutoUpdateCheck"] = true);
        var due = await runtime.CheckDesktopUpdateIfDueAsync("1.0.0", Token);
        Assert.Equal(new DesktopUpdateInfo("2.3.4", "https://github.com/newo-ether/AgoraDesktop/releases/tag/v2.3.4", "notes"), due);
        Assert.Null(await runtime.CheckDesktopUpdateIfDueAsync("1.0.0", Token));
        Assert.Equal(1, handler.Count);
        Assert.NotNull(await runtime.CheckDesktopUpdateAsync("1.0.0", Token));
        Assert.Equal(2, handler.Count);
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.github.com", request.RequestUri?.Host);
            Assert.Null(request.Headers.Authorization);
            Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
            Count++;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"tag_name":"v2.3.4","html_url":"https://github.com/newo-ether/AgoraDesktop/releases/tag/v2.3.4","body":"notes"}""") });
        }
    }

    private sealed class Retry : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Count == 1) throw new HttpRequestException(HttpRequestError.ConnectionError, "test");
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("data: {\"choices\":[],\"usage\":{\"total_tokens\":15}}\n\ndata: [DONE]\n\n",
                    System.Text.Encoding.UTF8, "text/event-stream")
            });
        }
    }
}
