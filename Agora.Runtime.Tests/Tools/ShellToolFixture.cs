using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

internal static class ShellToolFixture
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static OpenAiChatConfiguration Config => new(new Uri("https://example.invalid/v1/chat/completions"), "model");
    internal static AgentToolRegistry Tools(DesktopRuntime runtime, bool confirm = false)
    {
        runtime.Settings.Update(root =>
        {
            root["shellEnabled"] = true;
            root["localShellEnabled"] = true;
            root["shellConfirmEnabled"] = confirm;
        });
        return runtime.BuildTools("c", Config, false);
    }

    internal static Task<AgentToolResult> Run(AgentToolRegistry registry, string tool, object args) =>
        registry.ExecuteAsync(new ProviderToolCall("c1", "c1", tool, JsonSerializer.Serialize(args), JsonSerializer.SerializeToElement(new { })), Token);

    internal static async Task<JsonNode> Success(AgentToolRegistry registry, string tool, object args)
    {
        var result = await Run(registry, tool, args);
        Assert.False(result.IsError, result.Content);
        return JsonNode.Parse(result.Content)!;
    }
}
