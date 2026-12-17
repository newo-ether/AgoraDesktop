using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DesktopArchiveTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RuntimeRoundTripImportsTasksAndLoopsDisabledAndDoesNotDispatch()
    {
        var paths = DesktopRuntimeTests.Paths();
        var now = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(paths.Root);
        using (var seed = NativeConversationArchiveTests.Seed(paths.Database)) { }
        string archivePath = Path.Combine(paths.Root, "runtime.agora");
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.Automation.SaveTask(new("task", "Scheduled", "question", "0 9 * * *", null, "model", "instructions", TimeZoneInfo.Local.Id, true), now);
            runtime.StartLoop("c", 60, 3, "Continue");
            var result = await runtime.ExportConversationsAsync(archivePath, Token);
            Assert.Equal(1, result.Conversations);
        }
        using var archive = new NativeArchive(archivePath, Token);
        Assert.Single(archive.TaskRecords(Token));
        Assert.Single(archive.GraphRecords(Token), record => record.Array == "loops");
        await using var target = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var imported = await target.ImportConversationsAsync(archive, false, Token);
        Assert.Contains(imported.Warnings, warning => warning.Contains("disabled", StringComparison.Ordinal));
        Assert.False(Assert.Single(target.Automation.Tasks).Enabled);
        Assert.Null(Assert.Single(target.Automation.Tasks).NextFireAt);
        Assert.False(Assert.Single(target.Automation.Loops).Active);
        Assert.Empty(target.Automation.History);
        Assert.Equal("instructions", target.Automation.Tasks[0].SystemPrompt);
        Assert.Equal(2, target.Store.ReadSnapshot("c")!.Messages.Count);
        string roundtrip = Path.Combine(target.Paths.Root, "roundtrip.agora");
        await target.ExportConversationsAsync(roundtrip, Token);
        using var exported = new NativeArchive(roundtrip, Token);
        Assert.Equal("task", Assert.Single(exported.TaskRecords(Token)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task ImportRefusesHeldPrebindAndMailboxMutationsAndResumesAfterReservation()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var session = runtime.Host.OpenConversation("existing");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var mutation = Task.Run(() => runtime.Host.MutateArchiveAsync(() =>
        { entered.SetResult(); release.Wait(Token); return true; }, Token), Token);
        await entered.Task.WaitAsync(Token);
        try
        {
            Assert.Throws<InvalidOperationException>(() => runtime.Host.OpenConversation("new"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.MutateIdleGraphAsync(() => true, Token));
        }
        finally { release.Set(); }
        Assert.True(await mutation.WaitAsync(Token));
        Assert.True(await session.MutateIdleGraphAsync(() => true, Token));
        runtime.Host.OpenConversation("new");
    }

    [Fact]
    public async Task BusySessionBlocksReplaceWithoutTouchingGraphs()
    {
        var sourcePath = SqliteStorageSchemaTests.DatabasePath(); using var source = NativeConversationArchiveTests.Seed(sourcePath);
        string file = sourcePath + ".agora"; NativeConversationArchive.Export(source, file, sourcePath + ".workspace", Token);
        using var archive = new NativeArchive(file, Token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var session = runtime.Host.OpenConversation("busy");
        var identity = new Agora.Runtime.RunEffectIdentity("busy", 1, "r", 0, "input");
        await session.DispatchAsync(() => new Agora.Runtime.ConversationCommand.SendRequested(identity), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ImportConversationsAsync(archive, true, Token));
        Assert.Empty(runtime.Store.ReadConversations());
        Assert.NotNull(runtime.Host.OpenConversation("after-failure"));
    }
}
