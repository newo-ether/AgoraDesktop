using System.Security.Cryptography;
using System.Text.Json;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

// Counterpart to TestNativeInteropServer in Filo and FiloBranchLiveTest on Android.
// Exercise a real mailbox, graph, file store and pipe without a personal profile or provider.
public sealed class FiloBranchInteropTests
{
    private static string? KeyFile => Environment.GetEnvironmentVariable("FILO_TEST_AGORA_KEY_PATH");
    public static bool Enabled => !string.IsNullOrWhiteSpace(KeyFile) &&
        Environment.GetEnvironmentVariable("FILO_TEST_NATIVE_SOURCE") == "agora-desktop" &&
        Environment.GetEnvironmentVariable("FILO_TEST_NATIVE_DISPOSABLE") == "1" &&
        Environment.GetEnvironmentVariable("FILO_TEST_NATIVE_BRANCHES") == "1";

    [Fact(SkipUnless = nameof(Enabled), Skip = "Requires isolated Filo worker and Android branch test")]
    public async Task ServeIsolatedOwner()
    {
        var path = Path.GetFullPath(KeyFile!);
        var root = new DirectoryInfo(Path.GetDirectoryName(path)!);
        Assert.Equal("filo-remote.key", Path.GetFileName(path));
        Assert.StartsWith("agora-composer-", root.Name);
        Assert.False(root.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Empty(root.EnumerateFileSystemInfos());
        string Marker(string name) => Path.Combine(root.FullName, name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        int pass = 0, held = 0, workers = 0;
        LoopbackProviderServer? capture = null;
        await using var provider = capture = new LoopbackProviderServer(async (stream, cancel) =>
        {
            var input = await capture!.NextRequestAsync(cancel);
            using var doc = JsonDocument.Parse(input.Body);
            bool worker = doc.RootElement.GetProperty("model").GetString() == "worker";
            if (worker) Interlocked.Increment(ref workers);
            await LoopbackProviderServer.HeadersAsync(stream, cancel);
            if (input.Body.Contains("FILO_QUEUE_START") && Interlocked.Exchange(ref held, 1) == 0)
            {
                await File.WriteAllTextAsync(Marker("waiting"), "", cancel);
                while (!File.Exists(Marker("release"))) await Task.Delay(50, cancel);
            }
            int n = Interlocked.Increment(ref pass);
            var body = n == 1 ? Spawn() : JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = (worker ? "FILO_CHILD_" : "FILO_PARENT_") + n },
                    finish_reason = "stop" } }
            });
            await LoopbackProviderServer.WriteAsync(stream, "data: " + body + "\n\ndata: [DONE]\n\n", cancel);
        });
        await using var runtime = new DesktopRuntime(new DesktopDataPaths(root.FullName));
        var endpoint = provider.Endpoint.GetLeftPart(UriPartial.Authority);
        runtime.SaveProvider(new("Relay", ProviderProtocol.OpenAiChat, endpoint, false, ["root", "worker"]));
        runtime.SetEnabledModels([new("Relay", "root"), new("Relay", "worker")]);
        runtime.Settings.Update(s =>
        {
            s["titleGenerationEnabled"] = false;
            s["subagentToolsEnabled"] = true;
            s["subagentEnabledModels"] = new System.Text.Json.Nodes.JsonArray("Relay:worker");
        });
        var key = RandomNumberGenerator.GetBytes(32);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            await file.WriteAsync(key, token);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            await using var host = new FiloRemoteServer(new FiloSession(runtime, Marker("uploads")), key, path);
            await File.WriteAllTextAsync(Marker("ready"), "", token);
            while (!File.Exists(Marker("stop"))) await Task.Delay(100, token);
            Assert.True(workers >= 2);
            Assert.Equal(1, held);
            Assert.True(File.Exists(Marker("release")));
            Assert.Equal(3, runtime.ReadChatCatalog().Count());
        }
        finally { File.Delete(path); }
    }

    private static string Spawn()
    {
        var call = new
        {
            index = 0, id = "spawn-test", type = "function",
            function = new
            {
                name = "agent_spawn",
                arguments = JsonSerializer.Serialize(new { name = "child", task = "work", model_id = "Relay:worker" })
            }
        };
        return JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { tool_calls = new[] { call } }, finish_reason = "tool_calls" } }
        });
    }
}
