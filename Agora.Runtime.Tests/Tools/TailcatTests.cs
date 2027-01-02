using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class TailcatTests
{
    public static bool Enabled => Environment.GetEnvironmentVariable("AGORA_CONCH_LAB") != null;

    [Fact]
    public void PublicRecordContainsNoRoute()
    {
        string secret = "tc" + new string('x', 152);
        var config = ConchServerConfiguration.ViaTailcat("a", "Test", secret, true, "");
        Assert.DoesNotContain(secret, System.Text.Json.JsonSerializer.Serialize(config));
        Assert.DoesNotContain(secret, config.ToString());
        Assert.Throws<ArgumentException>(() => Tailcat.Origin(secret + "/"));
    }

    [Fact(SkipUnless = nameof(Enabled), Skip = "Requires disposable Go endpoint")]
    public async Task AuthenticatedRead()
    {
        var lab = Environment.GetEnvironmentVariable("AGORA_CONCH_LAB")!;
        var values = File.ReadAllLines(Path.Combine(lab, "conch"));
        var config = ConchServerConfiguration.ViaTailcat("a", "Test", values[0], true, "");
        using var unused = new HttpClient();
        var client = ConchClient.For(unused, config, values[1]);
        Assert.False(client.CanDelegate);
        var path = Path.Combine(lab, "sample");
        var response = await client.PostAsync("/file/read", new JsonObjectPayload(
            System.Text.Json.JsonSerializer.Serialize(new { path })), TestContext.Current.CancellationToken);
        using var data = System.Text.Json.JsonDocument.Parse(response.Json);
        Assert.True(File.ReadAllText(path) == data.RootElement.GetProperty("content").GetString());
        File.WriteAllText(Path.Combine(lab, "desktop.path"), (await Tailcat.AgoraPath(values[0], 14216)).ToString());
    }
}
