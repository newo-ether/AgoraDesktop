using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class AttachmentDeliveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> SendAsync(DesktopRuntime runtime)
    {
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("new"), "file-chat", new(server.Endpoint, "model"), Token);
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        using var wire = JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        return wire.RootElement.GetProperty("messages").EnumerateArray().Single(item =>
            item.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
    }

    [Fact]
    public async Task FourTypesUseManagedOriginalsWithoutEmbeddingOrExportingMachinePaths()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root => root["localShellEnabled"] = true);
        foreach (var (type, suffix) in new[] { ("image", "png"), ("pdf", "pdf"), ("video", "mp4"), ("file", "txt") })
        {
            Assert.True(runtime.AttachmentAsFile(type));
            string source = Path.Combine(paths.Root, "example." + suffix);
            await File.WriteAllTextAsync(source, "private content " + type, Token);
            await runtime.AddComposerFilesAsync("new", [source], Token);
            File.Delete(source);
        }
        var attachments = runtime.ReadComposerDraft("new").Attachments;
        Assert.Equal(4, attachments.Count);
        string content = await SendAsync(runtime);
        Assert.DoesNotContain("private content", content);
        foreach (var item in attachments)
        {
            Assert.True(item.AsFile);
            Assert.True(SqliteConversationStore.IsManagedAttachment(item.StagedPath, Path.Combine(paths.Root, "media")));
            Assert.Contains(JsonSerializer.Serialize(item.StagedPath), content);
            Assert.Equal("private content " + item.Type, await File.ReadAllTextAsync(item.StagedPath, Token));
        }
        var pair = new string('a', 64);
        var rootId = runtime.Store.ShareSync(pair, "file-chat");
        var tree = runtime.Store.ExportSyncRoot(pair, rootId);
        Assert.NotNull(tree);
        Assert.Equal(4, tree.Blobs!.Count);
        string export = JsonSerializer.Serialize(tree.Messages);
        Assert.DoesNotContain(Path.GetFileName(paths.Root), export);
        Assert.Contains("agora-media:", export);

        string archivePath = Path.Combine(paths.Root, "out.zip");
        NativeConversationArchive.Export(runtime.Store, archivePath, Path.Combine(paths.Root, "work"), Token,
            mediaRoot: Path.Combine(paths.Root, "media"));
        using var archive = new NativeArchive(archivePath, Token);
        Assert.Equal(4, archive.Names.Count(name => name.StartsWith("media/files/", StringComparison.Ordinal)));

        await using var peer = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.True(peer.Store.ApplySync(pair, tree));
        string peerId = Assert.Single(peer.Store.SharedSync(pair)).Key;
        var graph = peer.Store.ReadSnapshot(peerId)!;
        var user = graph.Messages.Single(row => row.Role == StoredMessageRole.User);
        var config = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1"), "model")
            .WithMediaRoot(Path.Combine(peer.Paths.Root, "media"));
        config.LocalFilesAvailable = () => peer.LocalShellEnabled;
        async Task<string> Project() =>
            (await OpenAiChatContext.CompileBodyAsync(graph, user.Id, config, Token))["messages"]![0]!["content"]!.GetValue<string>();
        string disabled = await Project();
        Assert.Contains("[Attachment unavailable]", disabled);
        Assert.DoesNotContain(Path.GetFileName(peer.Paths.Root), disabled);
        peer.Settings.Update(root => root["localShellEnabled"] = true);
        string reprojected = await Project();
        Assert.DoesNotContain(Path.GetFileName(paths.Root), reprojected);
        using var meta = JsonDocument.Parse(user.Payload.Element.GetProperty("attachmentMeta").GetString()!);
        foreach (var item in meta.RootElement.GetProperty("items").EnumerateArray())
        {
            string local = item.GetProperty("originalUri").GetString()!;
            Assert.Contains(JsonSerializer.Serialize(local), reprojected);
            Assert.True(SqliteConversationStore.IsManagedAttachment(local, Path.Combine(peer.Paths.Root, "media")));
            Assert.Equal("private content " + item.GetProperty("type").GetString(), await File.ReadAllTextAsync(local, Token));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignDraftPathIsRejectedBeforeProjectionOrFallback(bool enabled)
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root => root["localShellEnabled"] = enabled);
        string outside = Path.Combine(paths.Root, "private.txt");
        await File.WriteAllTextAsync(outside, "not attached", Token);
        runtime.Store.UpdateComposerDraft("new", draft => draft with
        {
            Attachments = [new DraftAttachment("test", "file.txt", outside, outside, "ready", Type: "file", AsFile: true)]
        });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(
            runtime.FreezeComposerInput("new"), "file-chat", new(new Uri("http://127.0.0.1:1"), "model"), Token));
        Assert.Equal("Attachment file unavailable.", exception.Message);
        Assert.Null(runtime.ReadComposerDraft("new").Attachments.Single().Text);
    }

    [Fact]
    public async Task ExplicitEmbedSurvivesRestartWithoutChangingOtherFileDefaults()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var first = new DesktopRuntime(paths))
        {
            first.ConfigureAttachmentAsFile("file", false);
        }
        await using var runtime = new DesktopRuntime(paths);
        Assert.False(runtime.AttachmentAsFile("file"));
        foreach (var type in new[] { "image", "video", "pdf" })
            Assert.True(runtime.AttachmentAsFile(type));
        runtime.Settings.Update(root => root["localShellEnabled"] = true);
        string source = Path.Combine(paths.Root, "notes.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        await runtime.AddComposerFilesAsync("new", [source], Token);
        Assert.False(runtime.ReadComposerDraft("new").Attachments.Single().AsFile);
        Assert.Equal("\n\n--- File: notes.txt ---\nhello", await SendAsync(runtime));
    }

    [Theory]
    [InlineData("localShellEnabled")]
    [InlineData("shellEnabled")]
    [InlineData("chat")]
    public async Task DisabledBeforeSendRevertsToEmbeddedText(string gate)
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        Assert.True(runtime.AttachmentAsFile("file"));
        Assert.False(runtime.LocalShellEnabled);
        runtime.Settings.Update(root => root["localShellEnabled"] = true);
        string source = Path.Combine(paths.Root, "notes.txt");
        await File.WriteAllTextAsync(source, "hello", Token);
        await runtime.AddComposerFilesAsync("new", [source], Token);
        Assert.True(runtime.ReadComposerDraft("new").Attachments.Single().AsFile);
        File.Delete(source);
        if (gate == "chat") await runtime.SetChatSwitchAsync("file-chat", "shellEnabled", false);
        else runtime.Settings.Update(root => root[gate] = false);
        Assert.Equal("\n\n--- File: notes.txt ---\nhello", await SendAsync(runtime));
        Assert.True(runtime.AttachmentAsFile("file"));
    }
}
