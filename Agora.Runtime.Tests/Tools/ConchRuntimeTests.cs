using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Runtime;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConchRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteToolUsesConfirmationAndDurableProviderContinuation(bool deny)
    {
        using var fixture = new ConchFixture(); using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(root => root["shellEnabled"] = true);
        runtime.SaveConch(new("s", "Synthetic Conch", new Uri("http://127.0.0.1:1/"), true), ConchFixture.Credential);
        int requests = 0;
        await using var provider = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            var body = Interlocked.Increment(ref requests) == 1 ? JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] {
                new { index = 0, id = "conch_call", function = new { name = "shell_exec", arguments = JsonSerializer.Serialize(new {
                    server = "Synthetic Conch", command = "synthetic command", workdir = "synthetic remote directory", timeout_ms = 1000 }) } } } }, finish_reason = "tool_calls" } } }) :
                "{\"choices\":[{\"delta\":{\"content\":\"remote round done\"},\"finish_reason\":\"stop\"}]}";
            await LoopbackProviderServer.WriteAsync(stream, "data: " + body + "\n\ndata: [DONE]\n\n", token);
        });
        // Provider sockets remain real; only the remote Conch transport is injected.
        using var providerHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var generation = new OpenAiChatGeneration(runtime.Store, new OpenAiChatClient(providerHttp));
        var tools = (AgentToolRegistry)typeof(DesktopRuntime).GetMethod("Tools", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(runtime, ["c", new OpenAiChatConfiguration(provider.Endpoint, "model")])!;
        var run = await generation.SendAsync(runtime.Host.OpenConversation("c"), new DirectSendRequest("c", new Agora.Storage.JsonObjectPayload("{\"text\":\"remote question\"}"),
            "model", newConversation: new Agora.Storage.StoredConversation("c", "Synthetic", null, 1, 1), conversationModelId: "model"), new(provider.Endpoint, "model"), TestContext.Current.CancellationToken, tools);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (runtime.ShellConfirmation.Pending is null) await Task.Delay(10, deadline.Token);
        Assert.Empty(fixture.Paths);
        runtime.ShellConfirmation.Resolve(runtime.ShellConfirmation.Pending.Id, !deny);
        Assert.Equal(RunStatus.Completed, (await run!.Completion.WaitAsync(deadline.Token)).Status);
        Assert.Equal(2, requests);
        if (deny) Assert.Empty(fixture.Paths);
        else
        {
            Assert.Equal(new[] { "/jobs/start", "/jobs/get", "/jobs/ack" }, fixture.Paths);
            await provider.NextRequestAsync(deadline.Token);
            using var followUp = JsonDocument.Parse((await provider.NextRequestAsync(deadline.Token)).Body);
            var output = followUp.RootElement.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool");
            Assert.Contains("state: succeeded", output.GetProperty("content").GetString());
            Assert.Contains("\n\nremote synthetic output", output.GetProperty("content").GetString());
            Assert.Contains(runtime.Store.ReadSnapshot("c")!.Messages, row => row.Payload.Json.Contains("remote synthetic output"));
        }
        Assert.DoesNotContain(ConchFixture.Credential, File.ReadAllText(runtime.Paths.Settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopCancelsOwnedRemoteJobButApplicationExitLeavesItRunning(bool exit)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var fixture = new ConchFixture { State = "running" }; using var http = new HttpClient(fixture);
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(root => { root["shellEnabled"] = true; root["shellConfirmEnabled"] = false; });
        runtime.SaveConch(new("s", "Synthetic Conch", new Uri("http://127.0.0.1:1/"), true), ConchFixture.Credential);
        try
        {
            var configuration = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/"), "model");
            var tools = (AgentToolRegistry)typeof(DesktopRuntime).GetMethod("Tools", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(runtime, ["c", configuration])!;
            var request = new DirectSendRequest("c", new Agora.Storage.JsonObjectPayload("{\"text\":\"remote\"}"), "model",
                newConversation: new Agora.Storage.StoredConversation("c", "Synthetic", null, 1, 1), conversationModelId: "model");
            var run = await runtime.Host.OpenConversation("c").SendAsync(request, async context =>
            {
                await tools.ExecuteAsync(new ProviderToolCall("call", "call", "shell_exec", JsonSerializer.Serialize(new {
                    server = "Synthetic Conch", command = "synthetic command", workdir = "synthetic remote directory", timeout_ms = 295000 }), JsonSerializer.SerializeToElement(new { })), context.CancellationToken);
                return new ExecutionOutcome(RunStatus.Completed, RunEndReason.ModelCompleted, new Agora.Storage.JsonObjectPayload("{}"));
            }, TestContext.Current.CancellationToken);
            await fixture.Polled.Task.WaitAsync(deadline.Token);
            if (exit) await runtime.DisposeAsync();
            else await runtime.Host.OpenConversation("c").StopAsync(TestContext.Current.CancellationToken);
            Assert.Equal(!exit, fixture.Stopped.Task.IsCompleted);
            Assert.Equal(exit ? "running" : "stopped", fixture.State);
            Assert.True((await run!.Completion.WaitAsync(TestContext.Current.CancellationToken)).Persisted);
        }
        finally { await runtime.DisposeAsync(); }
    }

    [Fact]
    public async Task ExpiredRemoteWaitKeepsOneJobAndNativeFilesUseSeparateApi()
    {
        using var fixture = new ConchFixture { State = "running" }; using var http = new HttpClient(fixture);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        runtime.Settings.Update(root => { root["shellEnabled"] = true; root["shellConfirmEnabled"] = false; });
        runtime.SaveConch(new("s", "Synthetic Conch", new Uri("http://127.0.0.1:1/"), true), ConchFixture.Credential);
        var tools = (AgentToolRegistry)typeof(DesktopRuntime).GetMethod("Tools", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(runtime, ["c", new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/"), "model")])!;
        var started = await tools.ExecuteAsync(new ProviderToolCall("call", "call", "shell_exec", JsonSerializer.Serialize(new {
            server = "Synthetic Conch", command = "synthetic command", workdir = "remote", timeout_ms = 1 }), JsonSerializer.SerializeToElement(new { })), TestContext.Current.CancellationToken);
        Assert.False(started.IsError);
        Assert.Contains("synthetic-job", started.Content);
        Assert.DoesNotContain("/jobs/stop", fixture.Paths);
        fixture.State = "succeeded";
        var waited = await tools.ExecuteAsync(new ProviderToolCall("wait", "wait", "shell_job_wait", "{\"server\":\"Synthetic Conch\",\"job_id\":\"synthetic-job\",\"timeout_ms\":1000}", JsonSerializer.SerializeToElement(new { })), TestContext.Current.CancellationToken);
        Assert.Contains("remote synthetic output", waited.Content);
        Assert.Equal(1, fixture.Paths.Count(path => path == "/jobs/start"));
        var file = await tools.ExecuteAsync(new ProviderToolCall("file", "file", "file_read", "{\"server\":\"Synthetic Conch\",\"path\":\"synthetic-path\"}", JsonSerializer.SerializeToElement(new { })), TestContext.Current.CancellationToken);
        Assert.False(file.IsError); Assert.Contains("synthetic file", file.Content);
        Assert.Contains("/file/read", fixture.Paths);
    }

    [Fact]
    public async Task ReopenRestoresProtectedKeyWithoutConnecting()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths)) runtime.SaveConch(new("s", "Synthetic", new Uri("http://127.0.0.1:1/"), true), "synthetic-secret");
        await using var reopened = new DesktopRuntime(paths);
        Assert.True(Assert.Single(reopened.ConchConfigurations).Enabled);
        Assert.True(reopened.HasConchSession("s"));
        Assert.Equal("synthetic-secret", reopened.ShellDevices.BeginEdit(reopened.ShellDevices.Read().Single()).ReadCredential());
        Assert.DoesNotContain("synthetic-secret", File.ReadAllText(paths.Settings));
    }
}
