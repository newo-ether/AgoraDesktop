using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FeedbackTests
{
    [Fact]
    public void ADecisionAboutAnEarlierReportCannotRetireItsReplacement()
    {
        var root = DesktopRuntimeTests.Paths().Root;
        var writer = new DesktopCrashReporter(root);
        var viewer = new DesktopCrashReporter(root);
        var fixture = new DesktopCrashHardware("Fixture", 4, 8L << 30);
        var first = writer.Write(new InvalidOperationException(), fixture);
        Assert.Equal(first, viewer.PendingReport());
        var second = writer.Write(new IOException(), fixture);
        Assert.False(viewer.ClearIfCurrent(first));
        Assert.Equal(second, writer.PendingReport());
        Assert.True(viewer.ClearIfCurrent(second));
        Assert.False(viewer.ClearIfCurrent(second));
        Assert.False(File.Exists(writer.PendingPath));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ParseMessageAcceptsOnlyBoundedCompletePayloads()
    {
        var message = SubmissionFeedback.ParseMessage("""
            {"message":{"id":" m1 ","title":" Thanks ","body":" Body ","buttonText":" Close "}}
            """);
        Assert.Equal(new SubmissionMessage("m1", "Thanks", "Body", "Close"), message);

        var noButton = SubmissionFeedback.ParseMessage("""
            {"message":{"id":"m1","title":"t","body":"b"}}
            """);
        Assert.Null(noButton!.ButtonText);

        Assert.Null(SubmissionFeedback.ParseMessage("""{"message":{"id":"m1","title":"t","body":"b","buttonText":"   "}}""")!.ButtonText);
        Assert.Null(SubmissionFeedback.ParseMessage("not json"));
        Assert.Null(SubmissionFeedback.ParseMessage("[]"));
        Assert.Null(SubmissionFeedback.ParseMessage("""{"message":"text"}"""));
        Assert.Null(SubmissionFeedback.ParseMessage("""{"message":{"id":"m1","title":"t"}}"""));
        string Payload(string id, string title, string body, string? button = null) => JsonSerializer.Serialize(new
        {
            message = new { id, title, body, buttonText = button }
        });
        Assert.Null(SubmissionFeedback.ParseMessage(Payload(new string('i', 129), "t", "b")));
        Assert.Null(SubmissionFeedback.ParseMessage(Payload("i", new string('t', 201), "b")));
        Assert.Null(SubmissionFeedback.ParseMessage(Payload("i", "t", new string('b', 8001))));
        Assert.Null(SubmissionFeedback.ParseMessage(Payload("i", "t", "b", new string('x', 81)))!.ButtonText);
        Assert.NotNull(SubmissionFeedback.ParseMessage(Payload(
            new string('i', 128), new string('t', 200), new string('b', 8000))));
    }

    [Fact]
    public async Task SubmitAcceptsOnlySuccessStatusAndToleratesUnusableResponse()
    {
        var handler = new StubHandler { Response = """{"message":{"id":"m1","title":"t","body":"b"}}""" };
        using var http = new HttpClient(handler);
        var accepted = await SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.RatingEndpoint, """{"rating":5}""", Token);
        Assert.True(accepted.Accepted);
        Assert.Equal("m1", accepted.Message!.Id);
        Assert.Equal("POST", handler.RequestMethod);
        Assert.Equal(SubmissionFeedback.RatingEndpoint, handler.Uri!.ToString());
        Assert.Equal("application/json", handler.ContentType);
        Assert.Equal("""{"rating":5}""", handler.Body);

        handler.Response = "";
        var empty = await SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, "{}", Token);
        Assert.True(empty.Accepted);
        Assert.Null(empty.Message);

        handler.Response = new string('x', 65_537);
        var oversized = await SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, "{}", Token);
        Assert.True(oversized.Accepted);
        Assert.Null(oversized.Message);

        handler.Status = HttpStatusCode.InternalServerError;
        handler.Response = """{"message":{"id":"m1","title":"t","body":"b"}}""";
        var rejected = await SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, "{}", Token);
        Assert.False(rejected.Accepted);
        Assert.Null(rejected.Message);

        handler.Failure = new HttpRequestException("offline");
        var failed = await SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, "{}", Token);
        Assert.False(failed.Accepted);
    }

    [Fact]
    public async Task SubmitRethrowsCallerCancellation()
    {
        var handler = new StubHandler { Block = true };
        using var http = new HttpClient(handler);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SubmissionFeedback.SubmitAsync(http, SubmissionFeedback.CrashEndpoint, "{}", cancelled.Token));
    }

    [Fact]
    public void CrashReportTruncatesTraceAndKeepsBoundedBreadcrumbs()
    {
        var root = Path.Combine(TestStorage.Root, "crash-" + Guid.NewGuid().ToString("N"));
        var reporter = new DesktopCrashReporter(root);
        reporter.Install(new DesktopCrashInfo("AgoraDesktop", "1.2.3", 12304));
        Assert.Null(reporter.PendingReport());
        Assert.Equal(Path.Combine(root, "crash", "pending.json"), reporter.PendingPath);

        for (int i = 0; i < 70; i++) reporter.Note(i is < 10 or 69 ? "App.start" : "Window.opened");
        reporter.Note("Window.opened sensitive data");
        reporter.Note("App.start\nsensitive");
        var crumbs = reporter.Breadcrumbs;
        Assert.Equal(DesktopCrashReporter.MaxBreadcrumbs, crumbs.Count);
        Assert.All(crumbs.SkipLast(1), item => Assert.Matches(@"^[0-9]{13} Window\.opened$", item));
        Assert.EndsWith(" App.start", crumbs[^1]);

        var error = new InvalidOperationException("sensitive");
        for (int i = 0; i < 2000; i++) error = new InvalidOperationException("sensitive", error);
        string report = reporter.Write(error, default);
        var chain = DesktopCrashReporter.TraceOf(report).Split(Environment.NewLine);
        Assert.Equal(64, chain.Length);
        Assert.All(chain.Skip(1), line => Assert.Equal("Caused by: System.InvalidOperationException", line));
        Assert.DoesNotContain("sensitive", report);
        Assert.Equal(report, reporter.PendingReport());
        using var json = JsonDocument.Parse(report);
        var rootElement = json.RootElement;
        Assert.Equal("AgoraDesktop", rootElement.GetProperty("packageName").GetString());
        Assert.Equal("1.2.3", rootElement.GetProperty("appVersion").GetString());
        Assert.Equal(12304, rootElement.GetProperty("versionCode").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(rootElement.GetProperty("os").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(rootElement.GetProperty("arch").GetString()));
        Assert.False(rootElement.TryGetProperty("cpuModel", out _));
        Assert.False(rootElement.TryGetProperty("logicalCores", out _));
        Assert.False(rootElement.TryGetProperty("totalRamBytes", out _));
        Assert.True(rootElement.GetProperty("ts").GetInt64() > 0);
        Assert.Equal(60, rootElement.GetProperty("breadcrumbs").GetArrayLength());
        Assert.Contains("InvalidOperationException", rootElement.GetProperty("trace").GetString());

        reporter.Clear();
        Assert.Null(reporter.PendingReport());

        File.WriteAllText(reporter.PendingPath, "");
        Assert.Null(reporter.PendingReport());
        File.WriteAllText(reporter.PendingPath, "not json");
        Assert.Equal("", DesktopCrashReporter.TraceOf("not json"));
    }

    [Fact]
    public async Task CrashSubmitAddsPackageNameToStoredReport()
    {
        var root = Path.Combine(TestStorage.Root, "crash-" + Guid.NewGuid().ToString("N"));
        var reporter = new DesktopCrashReporter(root);
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void TriggerCrash() => throw new FileNotFoundException("private-value", "private-path");
        var inner = Assert.Throws<FileNotFoundException>(TriggerCrash);
        reporter.Note("App.start");
        string report = reporter.Write(new InvalidOperationException("private-token", inner),
            new DesktopCrashHardware("Test CPU", 24, 64L << 30));
        var trace = DesktopCrashReporter.TraceOf(report);
        Assert.Contains(nameof(InvalidOperationException), trace);
        Assert.Contains(nameof(FileNotFoundException), trace);
        Assert.Contains(nameof(TriggerCrash), trace);
        Assert.DoesNotContain("FeedbackTests.cs", trace);
        Assert.DoesNotContain("private-", reporter.PendingReport());
        report = report.Insert(1, "\"localInfo\":\"private-local\",");
        string? preview = DesktopCrashReporter.SubmissionJson(report, "AgoraDesktop");
        Assert.NotNull(preview);
        var handler = new StubHandler { Response = """{"message":{"id":"m1","title":"t","body":"b"}}""" };
        using var http = new HttpClient(handler);
        var response = await reporter.SubmitAsync(http, report, "AgoraDesktop", Token);
        Assert.True(response.Accepted);
        Assert.Equal("m1", response.Message!.Id);
        Assert.Equal(SubmissionFeedback.CrashEndpoint, handler.Uri!.ToString());
        Assert.Equal(preview, handler.Body);
        using var payload = JsonDocument.Parse(handler.Body!);
        Assert.Equal("AgoraDesktop", payload.RootElement.GetProperty("packageName").GetString());
        Assert.Equal("Test CPU", payload.RootElement.GetProperty("cpuModel").GetString());
        Assert.Equal(24, payload.RootElement.GetProperty("logicalCores").GetInt32());
        Assert.Equal(64L << 30, payload.RootElement.GetProperty("totalRamBytes").GetInt64());
        Assert.EndsWith(" App.start", payload.RootElement.GetProperty("breadcrumbs")[0].GetString());
        Assert.Equal(trace, payload.RootElement.GetProperty("trace").GetString());
        Assert.DoesNotContain("private-", handler.Body);
        Assert.False(payload.RootElement.TryGetProperty("traceFormat", out _));

        var broken = await reporter.SubmitAsync(http, "not json", "AgoraDesktop", Token);
        Assert.False(broken.Accepted);
    }

    [Fact]
    public void CrashPreviewFiltersOldFreeTextAndNeverBackfillsCurrentHardware()
    {
        const string report = """
            {
              "traceFormat":"methods-v1","trace":"System.InvalidOperationException",
              "os":"Windows","arch":"x64","appVersion":"1.2.3","versionCode":1,"ts":123,
              "machineName":"private-host","userId":"private-user","serial":"private-serial",
              "cpuModel":{"model":"private-cpu"},"logicalCores":"private-cores",
              "breadcrumbs":["1800000000000 App.start","1800000000001 Window.opened",
                "1800000000002 App.start private-path","1800000000003 private-message",
                "private-prefix Window.opened",{"nested":"private-data"},null]
            }
            """;
        var preview = DesktopCrashReporter.SubmissionJson(report, "AgoraDesktop");
        Assert.NotNull(preview);
        Assert.DoesNotContain("private-", preview);
        using var payload = JsonDocument.Parse(preview);
        var root = payload.RootElement;
        Assert.Equal(8, root.EnumerateObject().Count());
        Assert.False(root.TryGetProperty("cpuModel", out _));
        Assert.False(root.TryGetProperty("logicalCores", out _));
        Assert.False(root.TryGetProperty("totalRamBytes", out _));
        Assert.Equal(["1800000000000 App.start", "1800000000001 Window.opened"],
            root.GetProperty("breadcrumbs").EnumerateArray().Select(item => item.GetString()!).ToArray());
    }

    [Fact]
    public async Task UnknownCrashReportsStayLocalWithoutOfferingOrSendingTheirTrace()
    {
        var root = Path.Combine(TestStorage.Root, "crash-" + Guid.NewGuid().ToString("N"));
        var reporter = new DesktopCrashReporter(root);
        Directory.CreateDirectory(Path.GetDirectoryName(reporter.PendingPath)!);
        const string legacy = """{"packageName":"AgoraDesktop","trace":"raw exception with private data"}""";
        File.WriteAllText(reporter.PendingPath, legacy);
        Assert.Null(reporter.PendingReport());
        Assert.Empty(DesktopCrashReporter.TraceOf(legacy));
        Assert.Null(DesktopCrashReporter.SubmissionJson(legacy, "AgoraDesktop"));
        var handler = new StubHandler();
        using var http = new HttpClient(handler);
        Assert.False((await reporter.SubmitAsync(http, legacy, "AgoraDesktop", Token)).Accepted);
        const string damaged = """{"traceFormat":"methods-v1","trace":"System.Exception","os":"\uD800"}""";
        Assert.Null(DesktopCrashReporter.SubmissionJson(damaged, "AgoraDesktop"));
        Assert.False((await reporter.SubmitAsync(http, damaged, "AgoraDesktop", Token)).Accepted);
        Assert.Null(handler.Uri);
        Assert.Equal(legacy, File.ReadAllText(reporter.PendingPath));
    }

    [Fact]
    public void OnlyCompleteLegacyDesktopReportsAreRetired()
    {
        var root = Path.Combine(TestStorage.Root, "crash-" + Guid.NewGuid().ToString("N"));
        var reporter = new DesktopCrashReporter(root);
        Directory.CreateDirectory(Path.GetDirectoryName(reporter.PendingPath)!);
        const string legacy = """{"packageName":"AgoraDesktop","trace":"raw","appVersion":"1","versionCode":1,"os":"Windows","arch":"x64","ts":1,"breadcrumbs":[]}""";
        foreach (string unknown in new[] { legacy.Replace("AgoraDesktop", "Other"), legacy[..^1],
            legacy.Replace("{", """{"traceFormat":"future",""") })
        {
            File.WriteAllText(reporter.PendingPath, unknown);
            Assert.Null(reporter.PendingReport());
            Assert.Equal(unknown, File.ReadAllText(reporter.PendingPath));
        }
        File.WriteAllText(reporter.PendingPath, legacy);
        Assert.Null(reporter.PendingReport());
        Assert.False(File.Exists(reporter.PendingPath));
        var report = reporter.Write(new Exception("private"), default);
        Assert.Equal(report, reporter.PendingReport());
    }

    [Fact]
    public void TraceLengthLimitDoesNotSplitFrames()
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void RecursiveFrame(int depth)
        {
            if (depth == 0) throw new InvalidOperationException();
            RecursiveFrame(depth - 1);
            GC.KeepAlive(depth);
        }
        var reporter = new DesktopCrashReporter(Path.Combine(TestStorage.Root, Guid.NewGuid().ToString("N")));
        var trace = DesktopCrashReporter.TraceOf(reporter.Write(Assert.Throws<InvalidOperationException>(() => RecursiveFrame(1200)), default));
        var lines = trace.Split(Environment.NewLine);
        Assert.InRange(trace.Length, DesktopCrashReporter.MaxTraceChars - lines[1].Length - Environment.NewLine.Length + 1,
            DesktopCrashReporter.MaxTraceChars);
        Assert.All(lines.Skip(1), line => Assert.Equal(lines[1], line));
    }

    [Fact]
    public async Task RatingPromptWaitsForFirstLaunchMessagesAndSevenDays()
    {
        var root = Path.Combine(TestStorage.Root, "rating-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new DesktopRuntime(new Agora.Storage.DesktopDataPaths(root));
        long first = 1_800_000_000_000;
        Assert.False(runtime.CheckRatingPrompt(first));
        Assert.Equal(first, runtime.Settings.Read().Element.GetProperty("firstLaunchTime").GetInt64());
        runtime.IncrementMessagesSent();
        runtime.IncrementMessagesSent();
        runtime.IncrementMessagesSent();
        Assert.Equal(3, runtime.TotalMessagesSent());

        Assert.False(runtime.CheckRatingPrompt(first + 7L * 86_400_000 - 1));
        Assert.True(runtime.CheckRatingPrompt(first + 7L * 86_400_000));

        runtime.MarkRatingPromptDismissed();
        Assert.False(runtime.CheckRatingPrompt(first + 30L * 86_400_000));
    }

    [Fact]
    public async Task RatingPromptRequiresThreeMessagesAndHonorsSubmission()
    {
        var root = Path.Combine(TestStorage.Root, "rating-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new DesktopRuntime(new Agora.Storage.DesktopDataPaths(root));
        long first = 1_800_000_000_000;
        Assert.False(runtime.CheckRatingPrompt(first));
        runtime.IncrementMessagesSent();
        runtime.IncrementMessagesSent();
        Assert.False(runtime.CheckRatingPrompt(first + 30L * 86_400_000));
        runtime.IncrementMessagesSent();
        Assert.True(runtime.CheckRatingPrompt(first + 30L * 86_400_000));
        runtime.MarkRatingPromptSubmitted();
        Assert.False(runtime.CheckRatingPrompt(first + 60L * 86_400_000));
    }

    [Fact]
    public async Task SubmissionMessagesAreClaimedOnce()
    {
        var root = Path.Combine(TestStorage.Root, "rating-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new DesktopRuntime(new Agora.Storage.DesktopDataPaths(root));
        Assert.True(runtime.ClaimSubmissionMessage("m1"));
        Assert.False(runtime.ClaimSubmissionMessage("m1"));
        Assert.True(runtime.ClaimSubmissionMessage("m2"));
        var stored = runtime.Settings.Read().Element.GetProperty("displayedSubmissionMessages").EnumerateArray()
            .Select(item => item.GetString()).ToArray();
        Assert.Equal(new[] { "m1", "m2" }, stored);
    }

    [Fact]
    public async Task SubmitRatingSendsOnlyFilledFields()
    {
        var handler = new StubHandler();
        using var http = new HttpClient(handler);
        var runtime = new DesktopRuntime(new Agora.Storage.DesktopDataPaths(
            Path.Combine(TestStorage.Root, "rating-" + Guid.NewGuid().ToString("N"))), http);
        try
        {
            var response = await runtime.SubmitRatingAsync(4, "AgoraDesktop", "1.2.3", 10203, "  ", "", " nice ", Token);
            Assert.True(response.Accepted);
            Assert.Equal(SubmissionFeedback.RatingEndpoint, handler.Uri!.ToString());
            using var sent = JsonDocument.Parse(handler.Body!);
            var root = sent.RootElement;
            Assert.Equal(4, root.GetProperty("rating").GetInt32());
            Assert.Equal("AgoraDesktop", root.GetProperty("app").GetString());
            Assert.Equal("1.2.3", root.GetProperty("appVersion").GetString());
            Assert.Equal(10203, root.GetProperty("versionCode").GetInt64());
            Assert.False(root.TryGetProperty("name", out _));
            Assert.False(root.TryGetProperty("email", out _));
            Assert.Equal(" nice ", root.GetProperty("comment").GetString());

            await runtime.SubmitRatingAsync(5, "AgoraDesktop", "1.2.3", 10203, "Neo", "ne@example.test", "", Token);
            using var filled = JsonDocument.Parse(handler.Body!);
            Assert.Equal("Neo", filled.RootElement.GetProperty("name").GetString());
            Assert.Equal("ne@example.test", filled.RootElement.GetProperty("email").GetString());
            Assert.False(filled.RootElement.TryGetProperty("comment", out _));
        }
        finally { await runtime.DisposeAsync(); }
    }

    [Fact]
    public async Task AcceptedUserInputIncrementsSentCounter()
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(),
            new HttpClient(new HttpClientHandler { UseProxy = false }));
        try
        {
            var receipt = await runtime.SendOrQueueAsync("c", "question", new OpenAiChatConfiguration(server.Endpoint, "model"), Token);
            Assert.NotNull(receipt.Run);
            Assert.True((await receipt.Run!.Acceptance.WaitAsync(Token)));
            await receipt.Run.Completion.WaitAsync(Token);
            Assert.Equal(1, runtime.TotalMessagesSent());
            var queued = await runtime.SendOrQueueAsync("c", "again", new OpenAiChatConfiguration(server.Endpoint, "model"), Token);
            Assert.True(queued.Queued || queued.Run is not null);
            Assert.Equal(2, runtime.TotalMessagesSent());
        }
        finally { await runtime.DisposeAsync(); }
    }

    [Fact]
    public async Task UpdateComparisonAndFailuresFollowComposeSemantics()
    {
        Assert.True(DesktopRuntime.CompareVersions("1.0.10", "1.0.9") > 0);
        Assert.True(DesktopRuntime.CompareVersions("1.0.9", "1.0.10") < 0);
        Assert.Equal(0, DesktopRuntime.CompareVersions("1.0", "1.0.0"));
        Assert.True(DesktopRuntime.CompareVersions("1.2.3.4", "1.2.3") > 0);
        Assert.Equal(0, DesktopRuntime.CompareVersions("1.x.0", "1.0.0"));

        var handler = new StubHandler
        {
            Response = """{"tag_name":"2.4.0","html_url":"https://example.test/r","body":null}"""
        };
        using var http = new HttpClient(handler);
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        try
        {
            var newer = await runtime.CheckDesktopUpdateAsync("1.0.0", Token);
            Assert.Equal(new DesktopUpdateInfo("2.4.0", "https://example.test/r", ""), newer);
            Assert.Null(await runtime.CheckDesktopUpdateAsync("2.4.0", Token));
            Assert.Null(await runtime.CheckDesktopUpdateAsync("2.4.1", Token));

            handler.Response = """{"tag_name":"v9.0.0"}""";
            Assert.Null(await runtime.CheckDesktopUpdateAsync("1.0.0", Token));

            handler.Status = HttpStatusCode.Forbidden;
            handler.Response = """{"tag_name":"v9.0.0","html_url":"https://example.test/r"}""";
            Assert.Null(await runtime.CheckDesktopUpdateAsync("1.0.0", Token));

            handler.Status = HttpStatusCode.OK;
            handler.Failure = new HttpRequestException("offline");
            Assert.Null(await runtime.CheckDesktopUpdateAsync("1.0.0", Token));
        }
        finally { await runtime.DisposeAsync(); }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Response { get; set; } = "";
        public Exception? Failure { get; set; }
        public bool Block { get; set; }
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        public string? ContentType { get; private set; }
        public string? RequestMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestMethod = request.Method.Method;
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Failure is not null) throw Failure;
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(Response, Encoding.UTF8, "application/json")
            };
        }
    }
}
