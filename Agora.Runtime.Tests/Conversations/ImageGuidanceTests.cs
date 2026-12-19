using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ImageGuidanceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonObjectPayload Input(string text, string[] images, object[]? items = null) => new(JsonSerializer.Serialize(new {
        text, images, attachmentMeta = JsonSerializer.Serialize(new { items = items ?? [] }) }));
    private static DirectSendRequest Build(SqliteConversationStore store, JsonObjectPayload input)
    {
        var graph = store.ReadSnapshot("c"); var parent = graph is null ? null : DesktopRuntime.SelectedMessages(graph).LastOrDefault();
        return new("c",input,"model",parent?.Id,parent?.RunId,graph is null ? new StoredConversation("c","images","model",1,1) : null,
            "model",expectedSelections:graph?.MessageSelections);
    }
    private static ExecutionOutcome Answer() => new(RunStatus.Completed,RunEndReason.ModelCompleted,new JsonObjectPayload("{\"text\":\"answer\"}"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedImagesKeepOrderDuplicatesAndMetadataOffsetsAfterCompletionOrStop(bool stop)
    {
        using var store = new SqliteConversationStore(SqliteStorageSchemaTests.DatabasePath()); await using var host = new RuntimeHost(store);
        var session = host.OpenConversation("c");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await session.SendOrQueueAsync(new JsonObjectPayload("{\"text\":\"first\"}"),input=>Build(store,input),async context=>
        { entered.SetResult(); await release.Task.WaitAsync(context.CancellationToken); return Answer(); },Token);
        await entered.Task.WaitAsync(Token);
        var one = Input("one",["owned-a","owned-a"],[new { type="image",file_name="first",image_index=0 },new { type="pdf",file_name="page",image_index=1,page_count=1 }]);
        var two = Input("",["owned-b"],[new { type="image",file_name="second",image_index=0 }]);
        Assert.True((await session.SendOrQueueAsync(one,input=>Build(store,input),_=>{ continued.SetResult(); return Task.FromResult(Answer()); },Token)).Queued);
        Assert.True((await session.SendOrQueueAsync(two,input=>Build(store,input),_=>Task.FromResult(Answer()),Token)).Queued);
        Assert.Equal(2,store.ReadSnapshot("c")!.Messages.Count);
        if (stop) await session.StopAsync(Token); else release.SetResult();
        await first.Run!.Completion.WaitAsync(Token); await continued.Task.WaitAsync(Token);
        var payload = store.ReadSnapshot("c")!.Messages.Single(row=>row.Role==StoredMessageRole.User&&row.RunId!=first.Run.Identity.RunId).Payload.Element;
        Assert.Equal("one\n\n",payload.GetProperty("text").GetString());
        Assert.Equal(new[] { "owned-a","owned-a","owned-b" },payload.GetProperty("images").EnumerateArray().Select(value=>value.GetString()));
        using var meta = JsonDocument.Parse(payload.GetProperty("attachmentMeta").GetString()!);
        Assert.Equal(new[] { 0,1,2 },meta.RootElement.GetProperty("items").EnumerateArray().Select(item=>item.GetProperty("image_index").GetInt32()));
        Assert.Equal(0,await session.PendingGuidanceCountAsync());
    }

    [Fact]
    public async Task ImageOnlyInputRunsThroughDesktopProviderAndPersistsExactPayload()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string media = Path.Combine(runtime.Paths.Root,"media"); Directory.CreateDirectory(media);
        string image = Path.Combine(media,"pixel.png"); byte[] bytes = [137,80,78,71,13,10,26,10,1,2,3]; await File.WriteAllBytesAsync(image,bytes,Token);
        await using var server = new LoopbackProviderServer(async (stream,token)=>
        {
            await LoopbackProviderServer.HeadersAsync(stream,token);
            await LoopbackProviderServer.WriteAsync(stream,"data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",token);
        });
        var input = Input("",[image],[new { type="image",file_name="pixel.png",image_index=0 }]);
        var receipt = await runtime.SendInputOrQueueAsync("c",input,new(server.Endpoint,"model"),Token);
        Assert.Equal(RunStatus.Completed,(await receipt.Run!.Completion.WaitAsync(Token)).Status);
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal("data:image/png;base64,"+Convert.ToBase64String(bytes),wire.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal(input,runtime.Store.ReadSnapshot("c")!.Messages.Single(row=>row.Role==StoredMessageRole.User).Payload);
        Assert.Equal("New Chat",runtime.Store.ReadSnapshot("c")!.Conversation.Title);
    }

    [Theory]
    [InlineData("{\"text\":\"\",\"images\":[]}")]
    [InlineData("{\"text\":\"x\",\"images\":[null]}")]
    [InlineData("{\"text\":\"x\",\"segments\":[]}")]
    [InlineData("{\"text\":\"x\",\"source\":3}")]
    [InlineData("{\"text\":\"x\",\"source\":\"not json\"}")]
    [InlineData("{\"text\":\"x\",\"source\":\"{\\\"kind\\\":\\\"bogus\\\"}\"}")]
    [InlineData("{\"text\":\"x\",\"images\":[\"a\"],\"attachmentMeta\":\"{\\\"items\\\":[{\\\"image_index\\\":2}]}\"}")]
    public async Task InvalidInputCannotEnterMailboxOrCreateConversation(string json)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        await Assert.ThrowsAsync<ArgumentException>(()=>runtime.SendInputOrQueueAsync("c",new JsonObjectPayload(json),new(new Uri("http://127.0.0.1:1"),"model"),Token));
        Assert.Empty(runtime.Store.ReadConversations());
    }
}
