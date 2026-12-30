using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloAnswerMediaTests
{
    private static StoredMessage Answer(string path, string? evidence = null, string chat = "c", string state = "succeeded", bool code = false)
    {
        var link = "shell://" + Uri.EscapeDataString(LocalShellTools.ServerName) + "/" +
            path.Replace('\\', '/').TrimStart('/').Replace(" ", "%20");
        var segments = new object[]
        {
            new { type = "tool", toolName = "shell_exec", toolState = state, toolTarget = LocalShellTools.ServerName,
                toolResult = evidence ?? JsonSerializer.Serialize(new { stdout = path + "\n" }) },
            new { type = "answer", content = code ? $"```\n![示例]({link})\n```" : $"![示例]({link})" }
        };
        return new StoredMessage("answer", chat, "u", "run", 1, StoredMessageRole.Model, StoredMessageStatus.Success,
            1, payload: new JsonObjectPayload(JsonSerializer.Serialize(new { segments })));
    }

    [Theory]
    [InlineData("clip one.wav", "audio/wav", "RIFF0000WAVEdata")]
    [InlineData("clip two.mp4", "video/mp4", "0000ftypisom")]
    public async Task ProjectOnlyOnMatchingSlotAndReauthorizeOnOpen(string name, string mime, string bytes)
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        SqliteStorageAdmissionTests.SeedConversation(runtime.Paths.Database);
        var path = Path.Combine(runtime.Paths.Root, name);
        File.WriteAllText(path, bytes);
        using var session = new FiloSession(runtime);
        var row = Answer(path);
        JsonElement[] Parts() => JsonSerializer.SerializeToElement(session.Project(row, null, null),
            JsonSerializerOptions.Web).EnumerateArray().ToArray();
        Assert.Equal(JsonValueKind.Null, Parts()[1].GetProperty("artifacts").ValueKind);
        runtime.Settings.Update(root => { root["localShellEnabled"] = true; root["shellEnabled"] = true; });
        var parts = Parts();
        Assert.Equal(JsonValueKind.Null, parts[0].GetProperty("artifacts").ValueKind);
        var asset = Assert.Single(parts[1].GetProperty("artifacts").EnumerateArray());
        Assert.Equal(name, asset.GetProperty("name").GetString());
        Assert.Equal(mime, asset.GetProperty("mime").GetString());
        Assert.Contains(asset.GetProperty("inlineLink").GetString()!, parts[1].GetProperty("text").GetString()!);
        string reference = asset.GetProperty("reference").GetString()!;
        Assert.Matches("^[a-f0-9]{64}$", reference);
        bool allowed = true;
        var media = new FiloAnswerMedia(_ => allowed);
        var command = JsonSerializer.SerializeToElement(new { id = "c", messageId = row.Id, reference });
        var user = new StoredMessage("u", "c", null, "run", 0, StoredMessageRole.User, StoredMessageStatus.Success, 0);
        var graph = new DurableGraphSnapshot(new StoredConversation("c", "", null, 1, 1),
            [new StoredRun("run", "c", null, RunStatus.Completed, 1, 0, 1, endedAt: 1, endReason: RunEndReason.ModelCompleted)], [user, row], [], []);
        var downloads = new FiloDownloads(runtime.Paths.Root);
        using (var stream = downloads.OpenAttachment(command, _ => graph, media))
        using (var reader = new StreamReader(stream)) Assert.Equal(bytes, reader.ReadToEnd());
        Assert.Throws<InvalidDataException>(() => downloads.OpenAttachment(command, _ => null, media));
        Assert.Throws<InvalidDataException>(() => media.Open(Answer(path, chat: "other"), reference));
        Assert.Throws<InvalidDataException>(() => media.Open(row, path));
        allowed = false;
        Assert.Throws<InvalidDataException>(() => media.Open(row, reference));
        allowed = true;
        File.AppendAllText(path, "changed");
        Assert.Throws<InvalidDataException>(() => media.Open(row, reference));
        Assert.Empty(media.Project(Answer(path, evidence: "unrelated")));
        Assert.Empty(media.Project(Answer(path, state: "failed")));
        Assert.Empty(media.Project(Answer(path, evidence: Path.Combine(runtime.Paths.Root, "child", name))));
        if (OperatingSystem.IsWindows())
        {
            string wsl = "/mnt/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
            Assert.Single(media.Project(Answer(path, evidence: JsonSerializer.Serialize(new { stdout = "output " + wsl + "\n" }))));
        }
        Assert.Empty(media.Project(Answer(path, code: true)));
        Assert.Empty(media.Project(Answer(path, evidence: path + ".bak")));
        File.WriteAllText(path, "invalid file contents");
        var invalid = Assert.Single(media.Project(row));
        Assert.Throws<InvalidDataException>(() => media.Open(row, invalid.Reference));
    }
}
