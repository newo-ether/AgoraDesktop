using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class VoiceNotificationTests
{
    [Fact]
    public async Task OnlyTheCallingChatIsQuietAcrossInterruptionAndDispatchDelay()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        bool Notify(string id, bool task = false, bool completed = true, bool wasCalling = false) =>
            runtime.ShouldNotifyCompletion(id, task, completed, wasCalling);

        Assert.True(Notify("chat"));
        runtime.SetVoiceCall("chat");
        bool wasCalling = runtime.IsVoiceCall("chat");
        Assert.True(wasCalling);
        Assert.False(Notify("chat")); // Call started while a toast was pending.
        Assert.False(Notify("chat", task: true));
        Assert.True(Notify("other"));
        Assert.False(Notify("other", completed: false));
        Assert.True(Notify("task", task: true, completed: false));
        runtime.SetVoiceCall("chat", "interrupted");
        Assert.False(Notify("chat"));
        runtime.SetVoiceCall(null);
        Assert.False(Notify("chat", wasCalling: wasCalling));
        Assert.True(Notify("chat"));

        runtime.Settings.Update(settings => settings["notifyReplies"] = false);
        Assert.False(Notify("chat"));
        Assert.True(Notify("task", task: true));
        runtime.Settings.Update(settings => settings["notifyTasks"] = false);
        Assert.False(Notify("task", task: true));
    }
}
