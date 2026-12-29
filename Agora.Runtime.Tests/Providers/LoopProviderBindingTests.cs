using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class LoopProviderBindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DesktopModelReference First = new("Relay", "m");
    private static readonly DesktopModelReference Second = new("Other", "m");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Capture : HttpMessageHandler
    {
        internal readonly TaskCompletionSource<string> Contacted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Contacted.TrySetResult(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }

    private static void Configure(DesktopRuntime runtime, DesktopModelReference model, string host)
    {
        runtime.SaveProvider(new(model.Provider, ProviderProtocol.OpenAiChat, "https://" + host + "/v1", false, [model.Model]));
        runtime.SetEnabledModels([.. runtime.ReadEnabledModels(), model]);
        Assert.NotNull(runtime.ReadChatModels(model.Prefixed).Configuration);
    }

    [Theory]
    [InlineData("recreate")]
    [InlineData("address")]
    [InlineData("select")]
    [InlineData("other")]
    [InlineData("rename")]
    public async Task LoopFollowsExplicitSelectionAndRejectsUnconfirmedReplacement(string mode)
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        using var handler = new Capture();
        using var client = new HttpClient(handler);
        var clock = new Clock();
        await using var runtime = new DesktopRuntime(paths, client, clock: clock);
        Configure(runtime, First, "first.example");
        await runtime.SelectConversationModelAsync(runtime.Store.ReadSnapshot("c")!.Conversation, First);
        var original = runtime.StartLoop("c", 10, 1);
        var chat = runtime.Store.ReadSnapshot("c")!.Conversation;
        if (mode == "rename") runtime.RenameProvider(First.Provider, "New Name");
        else if (mode != "address") runtime.DeleteProvider(First.Provider);
        Configure(runtime, First, "replacement.example");
        if (mode == "select") await runtime.SelectConversationModelAsync(chat, First);
        if (mode == "other")
        {
            Configure(runtime, Second, "other.example");
            await runtime.SelectConversationModelAsync(chat, Second);
        }
        clock.Now = original.NextFireAt!.Value;
        await runtime.TickAutomationAsync();
        if (mode is "recreate" or "address")
        {
            Assert.Equal(original, Assert.Single(runtime.Automation.Loops));
            Assert.Empty(runtime.Automation.History);
            Assert.False(handler.Contacted.Task.IsCompleted);
        }
        else
        {
            var host = mode switch { "rename" => "first.example", "other" => "other.example", _ => "replacement.example" };
            Assert.Equal(host, await handler.Contacted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayedLoopToolRequiresTheSameProviderThatOfferedIt(bool replace)
    {
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root => root["automationToolsEnabled"] = true);
        Configure(runtime, First, "first.example");
        await runtime.SelectConversationModelAsync(runtime.Store.ReadSnapshot("c")!.Conversation, First);
        var tools = runtime.BuildTools("c", runtime.ReadChatModels(First.Prefixed).Configuration!, false);
        if (replace)
        {
            runtime.DeleteProvider(First.Provider);
            Configure(runtime, First, "replacement.example");
        }
        var result = await tools.ExecuteAsync(new ProviderToolCall("loop", "loop", "loop_start",
            """{"interval_seconds":15}""", JsonSerializer.SerializeToElement(new { })), Ct);
        Assert.Equal(replace, result.IsError);
        if (replace) Assert.Empty(runtime.Automation.Loops);
        else Assert.True(Assert.Single(runtime.Automation.Loops).Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedSettingsCannotReplaceLocalProviderIdentities(bool replace)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Configure(runtime, First, "first.example");
        var selected = runtime.Automation.TaskProviders.Select(First.Prefixed);
        runtime.DeleteProvider(First.Provider);
        Configure(runtime, First, "replacement.example");
        var replacement = runtime.Automation.TaskProviders.Select(First.Prefixed);
        using var values = JsonDocument.Parse("""{"desktopTaskProviderIds":{"Relay":"legacy:Relay"},"imageGenEnabled":true}""");
        var imported = NativeSettingsArchive.Read(values.RootElement);
        runtime.Settings.Update(root => NativeSettingsArchive.Apply(root, imported, replace, id => id));
        var current = runtime.Automation.TaskProviders;
        Assert.Null(current.Resolve(selected));
        Assert.Equal(First.Prefixed, current.Resolve(replacement));
        Assert.DoesNotContain("desktopTaskProviderIds", NativeSettingsArchive.Capture(
            JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject()).Values.ToJsonString());
    }
}
