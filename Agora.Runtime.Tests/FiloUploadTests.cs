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
