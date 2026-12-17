using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ComposeDefaultsTests
{
    [Fact]
    public async Task FreshProfileUsesSharedDefaultsAndLocalExecutionRemainsOff()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        Assert.True(runtime.ReadContextOptions().CompactEnabled);
        Assert.True(runtime.EmptyContextUsage().CompactEnabled);
        Assert.Contains("conversation-state compactor", runtime.ReadContextOptions().Prompt);
        Assert.True(runtime.AutoGenerateTitle);
        Assert.True(runtime.AccessPastConversations);
        Assert.False(runtime.AutomationToolsEnabled);
        Assert.True(runtime.DesktopAutoUpdate);
        Assert.True(runtime.ShellEnabled);
        Assert.True(runtime.ChatSwitch("fresh", "shellEnabled"));
        Assert.True(runtime.ShellConfirmEnabled);
        Assert.False(runtime.LocalShellEnabled);
        Assert.True(runtime.WebSearchEnabled);
        Assert.False(runtime.McpToolsEnabled);
        Assert.False(runtime.SubagentsEnabled);
        Assert.Equal(new DesktopThinkingOptions(), runtime.ReadThinkingOptions());
        Assert.Equal(new DesktopAppearanceOptions(), runtime.ReadAppearanceOptions());
        runtime.Settings.Update(root =>
        {
            root["shellEnabled"] = false;
            root["titleGenerationEnabled"] = false;
            root["accessPastConversations"] = false;
            root["contextCompactEnabled"] = false;
            root["automationToolsEnabled"] = true;
        });
        Assert.False(runtime.ShellEnabled);
        Assert.False(runtime.ChatSwitch("fresh", "shellEnabled"));
        Assert.False(runtime.AutoGenerateTitle);
        Assert.False(runtime.AccessPastConversations);
        Assert.False(runtime.ReadContextOptions().CompactEnabled);
        Assert.True(runtime.AutomationToolsEnabled);
    }
}
