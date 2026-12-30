using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloUploadTests
{
    private static string Commit(string directory, string name, string content)
    {
        var id = Guid.NewGuid().ToString("N");
        var data = Encoding.UTF8.GetBytes(content);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, id + "-" + name), data);
        File.WriteAllText(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(new
        {
            id, name, size = data.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(data)),
            path = Path.Combine(Path.GetDirectoryName(directory)!, "unrelated.txt")
        }));
        return id;
    }

    [Fact]
    public async Task FileOnlyInputUsesComposerConversionWithoutConsumingAnOpenDraft()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        runtime.ConfigureAttachmentAsFile("file", false);
        string folder = Path.Combine(runtime.Paths.Root, "uploads");
        var id = Commit(folder, "example.csv", "answer\n42\n");
        File.WriteAllText(Path.Combine(runtime.Paths.Root, "unrelated.txt"), "NOT_PART_OF_THE_INPUT");
        string chat = new Guid(SHA256.HashData("filo-create/test"u8).AsSpan(0, 16)).ToString("N");
        runtime.WriteComposerText(chat, "unfinished on desktop");
        using var session = new FiloSession(runtime, folder);
        var cmd = JsonSerializer.SerializeToElement(new { op = "create-files", clientId = "test", text = "", model = "Relay:a", uploadIds = new[] { id } });
        await session.DispatchAsync(cmd, token);
        var request = await server.NextRequestAsync(token);
        Assert.Contains("example.csv", request.Body);
        Assert.Contains("answer\\n42", request.Body);
        Assert.DoesNotContain("NOT_PART_OF_THE_INPUT", request.Body);
        Assert.DoesNotContain("unfinished on desktop", request.Body);
        Assert.Equal("unfinished on desktop", runtime.ReadComposerDraft(chat).Text);
        Assert.Equal(chat, Assert.Single(runtime.ReadChatCatalog()).Id);
        var page = JsonSerializer.SerializeToElement(await session.DispatchAsync(
            JsonSerializer.SerializeToElement(new { op = "page", id = chat }), token), JsonSerializerOptions.Web);
        var user = page.GetProperty("messages")[0];
        var attachment = user.GetProperty("artifacts")[0];
        Assert.Equal("example.csv", attachment.GetProperty("name").GetString());
        Assert.DoesNotContain("answer", user.ToString());
        Assert.DoesNotContain("uploads", user.ToString());
        var reference = attachment.GetProperty("reference").GetString();
        JsonElement Request(string? row, string? handle) => JsonSerializer.SerializeToElement(new
            { op = "attachment", id = chat, messageId = row, reference = handle });
        var messageId = user.GetProperty("id").GetString();
        using var content = new StreamReader(session.OpenAttachment(Request(messageId, reference)));
        Assert.Equal("answer\n42\n", await content.ReadToEndAsync(token));
        Assert.Throws<InvalidDataException>(() => session.OpenAttachment(Request(messageId, "unrelated.txt")));
        Assert.Throws<InvalidDataException>(() => session.OpenAttachment(Request("unknown", reference)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DispatchAsync(cmd, token));
    }

    [Fact]
    public async Task RemovingIntegrationDuringPreparationRejectsBeforeRemoteOwnershipTransfers()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        await using var server = new LoopbackProviderServer(LoopbackProviderServer.WaitForDisconnectAsync);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, server.Endpoint.GetLeftPart(UriPartial.Authority), false, ["a"]));
        runtime.SetEnabledModels([new("Relay", "a")]);
        runtime.ConfigureAttachmentAsFile("image", false);
        string uploads = Path.Combine(runtime.Paths.Root, "uploads");
        var id = Commit(uploads, "x.png", "x");
        using var session = new FiloSession(runtime, uploads);
        var command = JsonSerializer.SerializeToElement(new
            { op = "create-files", clientId = "x", text = "x", model = "Relay:a", uploadIds = new[] { id } });
        bool enabled = true;
        string? staged = null;
        runtime.ConfigureImagePreparer((source, _, _) =>
        {
            staged = source;
            Volatile.Write(ref enabled, false);
            return Task.FromResult(new PreparedDraftImage(source, "x.png", 1, 1));
        });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.DispatchAsync(command, token, () => Volatile.Read(ref enabled)));
        Assert.NotNull(staged);
        Assert.False(File.Exists(staged));
        Assert.True(File.Exists(Path.Combine(uploads, id + "-x.png")));
        Assert.Empty(runtime.ReadChatCatalog());
        Assert.Equal(0, server.RequestCount);
        Assert.Equal(0, runtime.TotalMessagesSent());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RetiredInstallationCannotAdmitAWaitingRemoteInput(bool busy, bool closeServices)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackProviderServer(async (stream, cancellation) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, cancellation);
            await finish.Task.WaitAsync(cancellation);
            await LoopbackProviderServer.WriteAsync(stream,
                "data: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", cancellation);
        });
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var model = new OpenAiChatConfiguration(server.Endpoint, "a");
        var mailbox = runtime.Host.OpenConversation("x");
        ExecutionRun? first = null;
        using var release = new ManualResetEventSlim();
        try
        {
            if (busy)
            {
                using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
                first = (await runtime.Filo.SendAsync(new("x", "x1", "a", model, false), session.Token)).Run!;
                await session.CancelAsync();
                await server.NextRequestAsync(token);
                Assert.False(first.Completion.IsCompleted);
            }
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var barrier = mailbox.InvokeAsync(() =>
            {
                entered.SetResult();
                release.Wait(token);
                return true;
            }, token);
            await entered.Task.WaitAsync(token);
            Task<SendReceipt> stale;
            using (var installation = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                stale = runtime.Filo.SendAsync(new("x", "x2", "b", model, busy), installation.Token);
                Assert.False(stale.IsCompleted);
                if (closeServices) await runtime.RemoteServices.CloseAsync().WaitAsync(token);
                else await installation.CancelAsync();
            }
            release.Set();
            await barrier.WaitAsync(token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale);
            Assert.Empty(await mailbox.ReadQueueAsync());
            Assert.Equal(busy ? 1 : 0, runtime.TotalMessagesSent());
            Assert.Equal(busy, runtime.Store.ReadChatHeader("x") != null);
            if (busy && closeServices) Assert.False(first!.Completion.IsCompleted);
            if (busy && !closeServices)
            {
                // Retirement after the queue receipt cannot revoke accepted input.
                using var later = CancellationTokenSource.CreateLinkedTokenSource(token);
                var accepted = await runtime.Filo.SendAsync(new("x", "x2", "b", model, true), later.Token);
                await later.CancelAsync();
                Assert.Equal(accepted.QueueId, Assert.Single(await mailbox.ReadQueueAsync()).Id);
                Assert.True(await mailbox.RemoveQueuedAsync(accepted.QueueId!));
            }
        }
        finally
        {
            release.Set();
            finish.TrySetResult();
            foreach (var item in await mailbox.ReadQueueAsync()) await mailbox.RemoveQueuedAsync(item.Id);
            if (first != null) await first.Completion.WaitAsync(token);
        }
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("header")]
    [InlineData("part")]
    [InlineData("complete")]
    public async Task DownloadOnlyTransfersBlocksAuthorizedAtWriteTime(string until)
    {
        var token = TestContext.Current.CancellationToken;
        var bytes = new byte[2 * 1024 * 1024 + 1];
        Array.Fill<byte>(bytes, 42);
        using var input = new MemoryStream(bytes, writable: false);
        using var output = new MemoryStream();
        var header = JsonSerializer.SerializeToUtf8Bytes(new { size = input.Length });
        int offset = sizeof(int) + header.Length;
        bool Enabled() => until switch
        {
            "denied" => false,
            "header" => output.Length < offset,
            "part" => output.Length <= offset,
            _ => true
        };
        await FiloRemoteServer.WriteAttachmentAsync(input, output, Enabled, token);
        var frame = output.ToArray();
        if (until == "denied") { Assert.Empty(frame); return; }
        Assert.Equal(header.Length, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(frame));
        Assert.Equal(header, frame[sizeof(int)..offset]);
        int written = frame.Length - offset;
        if (until == "header") Assert.Equal(0, written);
        else if (until == "part") Assert.InRange(written, 1, bytes.Length - 1);
        else Assert.Equal(bytes.Length, written);
        Assert.True(bytes.AsSpan(0, written).SequenceEqual(frame.AsSpan(offset)));
    }

    [Fact]
    public async Task OnlyCompleteUniqueUploadsFromTheSelectedUserAreAdmitted()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        string root = Path.Combine(runtime.Paths.Root, "uploads");
        var id = Commit(root, "note.txt", "okay");
        using var session = new FiloSession(runtime, root);
        async Task Refuse(params string[] ids)
        {
            var cmd = JsonSerializer.SerializeToElement(new { op = "create-files", text = "send", clientId = "test", uploadIds = ids });
            await Assert.ThrowsAsync<InvalidDataException>(() => session.DispatchAsync(cmd, token));
            Assert.Empty(runtime.ReadChatCatalog());
        }
        await Refuse();
        await Refuse("../note.txt");
        await Refuse(id, id);
        await Refuse(Guid.NewGuid().ToString("N"));
        File.WriteAllText(Path.Combine(root, id + "-note.txt"), "oops");
        await Refuse(id);
    }
}
