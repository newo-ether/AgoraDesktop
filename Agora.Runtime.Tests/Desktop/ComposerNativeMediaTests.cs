using static Agora.Runtime.Tests.SyntheticMediaFixture;
using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ComposerNativeMediaTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<DraftAttachment> Settled(DesktopRuntime runtime, string owner)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token); deadline.CancelAfter(TimeSpan.FromSeconds(45));
        while (runtime.ReadComposerDraft(owner).Attachments.Single().State == "processing") await Task.Delay(10, deadline.Token);
        return runtime.ReadComposerDraft(owner).Attachments.Single();
    }

    [Fact]
    public async Task PdfInspectsEveryPageAndSendsOnlySelectedPreparedImagesInOrder()
    {
        var paths = DesktopRuntimeTests.Paths(); await using var runtime = new DesktopRuntime(paths);
        string source = WritePdf(paths.Root); await runtime.AddComposerFilesAsync("pdf", [source], Token);
        var item = await Settled(runtime, "pdf");
        Assert.Equal("pdf", item.Type); Assert.Equal("selecting", item.State); Assert.Equal(6, item.PageCount);
        Assert.Equal(6, item.Previews!.Count); Assert.All(item.Previews, path => Assert.True(File.Exists(path)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(runtime.FreezeComposerInput("pdf"), "c", new(new Uri("http://127.0.0.1:1"), "model"), Token));
        Assert.Throws<ArgumentException>(() => runtime.SelectComposerPdfPages("pdf", item.Id, []));
        Assert.Throws<InvalidOperationException>(() => runtime.SelectComposerPdfPages("pdf", item.Id, [6]));
        runtime.SelectComposerPdfPages("pdf", item.Id, [5, 1]);
        var ready = runtime.ReadComposerDraft("pdf").Attachments.Single(); Assert.Equal("ready", ready.State);
        Assert.Equal(new[] { 1, 5 }, ready.SelectedPages); Assert.Equal(new[] { item.Previews[1], item.Previews[5] }, ready.Artifacts);
        File.Delete(source); File.Delete(item.StagedPath);
        await using var server = CompletionServer();
        var sent = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("pdf"), "pdf-chat", new(server.Endpoint, "model"), Token);
        Assert.Equal(RunStatus.Completed, (await sent.Run!.Completion.WaitAsync(Token)).Status);
        var payload = runtime.Store.ReadSnapshot("pdf-chat")!.Messages.Single(row => row.Role == StoredMessageRole.User).Payload.Element;
        Assert.Equal(ready.Artifacts, payload.GetProperty("images").EnumerateArray().Select(value => value.GetString()));
        using var metadata = JsonDocument.Parse(payload.GetProperty("attachmentMeta").GetString()!);
        var meta = metadata.RootElement.GetProperty("items")[0]; Assert.Equal(2, meta.GetProperty("page_count").GetInt32());
        Assert.Equal(new[] { 1, 5 }, meta.GetProperty("page_indices").EnumerateArray().Select(value => value.GetInt32()));
        Assert.Empty(runtime.ReadComposerDraft("pdf").Attachments);
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        Assert.Equal(2, wire.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().Count(value => value.GetProperty("type").GetString() == "image_url"));
    }

    [Fact]
    public async Task VideoSelectionExtractsFramesBeforeSendAndSurvivesReopen()
    {
        var paths = DesktopRuntimeTests.Paths(); string id;
        await using (var runtime = new DesktopRuntime(paths))
        {
            string video = await WriteVideoAsync(paths.Root, Token); await runtime.AddComposerFilesAsync("video", [video], Token);
            var item = await Settled(runtime, "video"); Assert.Equal("selecting", item.State); Assert.Equal("video", item.Type);
            Assert.InRange(item.DurationMs!.Value, 1900, 2100); Assert.Single(item.Previews!); id = item.Id;
            File.Delete(video);
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal("selecting", reopened.ReadComposerDraft("video").Attachments.Single().State);
        await reopened.SelectComposerVideoFramesAsync("video", id, 3, 666, Token);
        var ready = await Settled(reopened, "video"); Assert.Equal("ready", ready.State); Assert.Equal(3, ready.Artifacts!.Count);
        Assert.Equal(3, ready.FrameCount); Assert.Equal(666, ready.IntervalMs); Assert.All(ready.Artifacts, path => Assert.True(new FileInfo(path).Length > 0));
        await using var server = CompletionServer();
        var sent = await reopened.SendComposerInputAsync(reopened.FreezeComposerInput("video"), "video-chat", new(server.Endpoint, "model"), Token);
        Assert.Equal(RunStatus.Completed, (await sent.Run!.Completion.WaitAsync(Token)).Status);
        var payload = reopened.Store.ReadSnapshot("video-chat")!.Messages.Single(row => row.Role == StoredMessageRole.User).Payload.Element;
        Assert.Equal(3, payload.GetProperty("images").GetArrayLength());
        using var metadata = JsonDocument.Parse(payload.GetProperty("attachmentMeta").GetString()!);
        var itemMeta = metadata.RootElement.GetProperty("items")[0]; Assert.Equal(3, itemMeta.GetProperty("frame_count").GetInt32());
        Assert.Equal(666, itemMeta.GetProperty("interval_ms").GetInt64()); Assert.True(File.Exists(itemMeta.GetProperty("originalUri").GetString()));
    }

    [Fact]
    public async Task CorruptMediaFailsRetryablyAndDormantProcessingRestartsOnlyOnOwnerOpen()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            string corrupt = Path.Combine(paths.Root, "bad.pdf"); await File.WriteAllTextAsync(corrupt, "not a PDF", Token);
            await runtime.AddComposerFilesAsync("bad", [corrupt], Token);
            var failed = await Settled(runtime, "bad"); Assert.Equal("failed", failed.State); Assert.NotNull(failed.Error);
            string source = WritePdf(paths.Root, 1);
            runtime.Store.UpdateComposerDraft("dormant", draft => draft with { Attachments = [new("restore", "restored.pdf", source, null, "processing", Type: "pdf")] });
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal("processing", reopened.ReadComposerDraft("dormant").Attachments.Single().State);
        Assert.Equal("failed", reopened.ReadComposerDraft("bad").Attachments.Single().State);
        reopened.OpenComposerDraft("dormant"); var selected = await Settled(reopened, "dormant");
        Assert.Equal("selecting", selected.State); Assert.Single(selected.Previews!);
        reopened.RemoveComposerImage("dormant", selected.Id); Assert.Empty(reopened.ReadComposerDraft("dormant").Attachments);
    }

    [Fact]
    public async Task VideoForkArchiveRestoresOwnedSourceAndFramesAfterOriginalRootIsRemoved()
    {
        var sourcePaths = DesktopRuntimeTests.Paths(); var targetPaths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(targetPaths.Root);
        string archivePath = Path.Combine(targetPaths.Root, "video-roundtrip.agora"), forkId;
        byte[] videoBytes; byte[][] frameBytes;
        await using (var source = new DesktopRuntime(sourcePaths))
        {
            string video = await WriteVideoAsync(sourcePaths.Root, Token);
            await source.AddComposerFilesAsync("video", [video], Token);
            var selection = await Settled(source, "video");
            await source.SelectComposerVideoFramesAsync("video", selection.Id, 2, 1000, Token);
            var ready = await Settled(source, "video");
            Assert.Equal("ready", ready.State);
            videoBytes = await File.ReadAllBytesAsync(ready.StagedPath, Token);
            frameBytes = ready.Artifacts!.Select(File.ReadAllBytes).ToArray();
            await using var server = CompletionServer();
            var receipt = await source.SendComposerInputAsync(source.FreezeComposerInput("video"), "video-chat", new(server.Endpoint, "model"), Token);
            Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
            forkId = (await source.ForkConversationAsync("video-chat", token: Token)).Id;
            await source.ExportConversationsAsync(archivePath, Token);
        }
        using (var pool = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = sourcePaths.Database }.ToString()))
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(pool);
        Directory.Delete(sourcePaths.Root, true);
        await using var target = new DesktopRuntime(targetPaths);
        using var archive = new NativeArchive(archivePath);
        var imported = await target.ImportConversationsAsync(archive, false, Token);
        Assert.Equal(2, imported.Conversations);
        var user = target.Store.ReadSnapshot(forkId)!.Messages.Single(row => row.Role == StoredMessageRole.User).Payload.Element;
        var images = user.GetProperty("images").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(2, images.Length);
        for (int index = 0; index < images.Length; index++)
        {
            Assert.StartsWith(Path.Combine(targetPaths.Root, "media"), images[index]);
            Assert.Equal(frameBytes[index], await File.ReadAllBytesAsync(images[index], Token));
        }
        using var metadata = JsonDocument.Parse(user.GetProperty("attachmentMeta").GetString()!);
        var meta = metadata.RootElement.GetProperty("items")[0];
        Assert.False(meta.GetProperty("unavailable").GetBoolean()); Assert.Equal(2, meta.GetProperty("page_count").GetInt32());
        Assert.Equal(2, meta.GetProperty("frame_count").GetInt32()); Assert.Equal(1000, meta.GetProperty("interval_ms").GetInt64());
        string restoredSource = meta.GetProperty("originalUri").GetString()!;
        Assert.StartsWith(Path.Combine(targetPaths.Root, "media"), restoredSource);
        Assert.Equal(videoBytes, await File.ReadAllBytesAsync(restoredSource, Token));
    }

    [Fact]
    public async Task DisguisedPlaylistCannotReadNetworkSources()
    {
        var paths = DesktopRuntimeTests.Paths(); await using var runtime = new DesktopRuntime(paths);
        await using var server = CompletionServer();
        string disguised = Path.Combine(paths.Root, "playlist.mp4");
        await File.WriteAllTextAsync(disguised, "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\n" + server.Endpoint + "\n#EXT-X-ENDLIST\n", Token);
        await runtime.AddComposerFilesAsync("playlist", [disguised], Token);
        var item = await Settled(runtime, "playlist");
        Assert.Equal("failed", item.State); Assert.Equal(0, server.RequestCount);
        Assert.Null(item.Artifacts);
    }

    [Theory]
    [InlineData(9999, 3)] [InlineData(10000, 5)] [InlineData(30000, 8)] [InlineData(60000, 12)]
    public void VideoDefaultsMatchReference(long duration, int frames) => Assert.Equal(frames, NativeDraftMediaProcessor.DefaultFrameCount(duration));

    private static LoopbackProviderServer CompletionServer() => new(async (stream, token) =>
    {
        await LoopbackProviderServer.HeadersAsync(stream, token);
        await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
    });
}
