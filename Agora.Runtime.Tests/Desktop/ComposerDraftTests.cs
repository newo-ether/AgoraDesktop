using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ComposerDraftTests
{
    private static CancellationToken Token=>TestContext.Current.CancellationToken;
    [Fact]
    public void DraftReopensAndExactConsumptionPreservesNewTextAndNewAttachments()
    {
        string database=SqliteStorageSchemaTests.DatabasePath();
        using(var store=new SqliteConversationStore(database))
        {
            var original=store.UpdateComposerDraft("new",draft=>draft with { Text="sent",Attachments=[new("a","a.png","stage", "owned", "ready")] });
            store.UpdateComposerDraft("new",draft=>draft with { Text="later",Attachments=draft.Attachments.Append(new("b","b.png","stage-b",null,"processing")).ToArray() });
            store.ConsumeComposerDraft(new("new",original.TextRevision,original.Text,["a"]));
        }
        using var reopened=new SqliteConversationStore(database);
        Assert.Equal("later",reopened.ReadComposerDraft("new").Text);
        Assert.Equal("b",Assert.Single(reopened.ReadComposerDraft("new").Attachments).Id);
        Assert.Equal(ComposerDraft.Empty,reopened.ReadComposerDraft("another"));
    }

    [Fact]
    public void AcceptedNewChatDraftMovesLaterTextAtomicallyAndRejectsOccupiedDestination()
    {
        string database = SqliteStorageSchemaTests.DatabasePath();
        using var store = new SqliteConversationStore(database);
        store.UpdateComposerDraft("new-chat", draft => draft with { Text = "later input", Attachments = [new("a", "a.png", "staged", "ready", "ready")] });
        store.MoveComposerDraft("new-chat", "created-chat");
        Assert.Equal("later input", store.ReadComposerDraft("created-chat").Text);
        Assert.Equal("a", Assert.Single(store.ReadComposerDraft("created-chat").Attachments).Id);
        Assert.Empty(store.ReadComposerDraft("new-chat").Text);
        Assert.Empty(store.ReadComposerDraft("new-chat").Attachments);
        store.UpdateComposerDraft("new-chat", draft => draft with { Text = "new workspace" });
        Assert.Throws<InvalidOperationException>(() => store.MoveComposerDraft("new-chat", "created-chat"));
        Assert.Equal("new workspace", store.ReadComposerDraft("new-chat").Text);
        Assert.Equal("later input", store.ReadComposerDraft("created-chat").Text);
        using var raw = SqliteStorageSchemaTests.Open(database);
        SqliteStorageSchemaTests.Sql(raw, "CREATE TRIGGER move_fail BEFORE UPDATE ON composer_drafts WHEN NEW.owner='new-chat' BEGIN SELECT RAISE(ABORT,'injected'); END");
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.MoveComposerDraft("new-chat", "empty-chat"));
        Assert.Empty(store.ReadComposerDraft("empty-chat").Text);
        Assert.Equal("new workspace", store.ReadComposerDraft("new-chat").Text);
    }

    [Fact]
    public void VersionTwoDraftMigrationBacksUpAndPreservesAutomation()
    {
        string database=SqliteStorageSchemaTests.DatabasePath();
        using(var store=new SqliteConversationStore(database)) { }
        using(var raw=SqliteStorageSchemaTests.Open(database)) SqliteStorageSchemaTests.Sql(raw,SqliteStorageSchemaTests.RemoveSyncSchema+"DROP TABLE composer_drafts; PRAGMA user_version=2; INSERT INTO automation_state VALUES(1,'{\"retained\":true}')");
        using(var store=new SqliteConversationStore(database)) Assert.Equal("",store.ReadComposerDraft("new").Text);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(database)!,Path.GetFileName(database)+".v2-*.backup.sqlite"));
        using var verify=SqliteStorageSchemaTests.Open(database); using var command=verify.CreateCommand();
        command.CommandText="SELECT payload FROM automation_state"; Assert.Equal("{\"retained\":true}",command.ExecuteScalar());
    }

    [Fact]
    public async Task DecodeFailureCanRetryAnAlreadyPreparedAttachment()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var path = Path.Combine(runtime.Paths.Root, "image.png");
        var item = new DraftAttachment("a", "image.png", path, path, "ready");
        runtime.Store.UpdateComposerDraft("editor", draft => draft with { Attachments = [item] });
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer((staged, _, _) =>
        {
            retried.SetResult();
            return Task.FromResult(new PreparedDraftImage(staged, "image.png", 1, 1));
        });
        var editor = new ComposerSession(runtime, "editor");
        editor.Open();
        editor.Retry(Assert.Single(editor.Draft.Attachments));
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task LinkFallbackDoesNotRewriteADraftAfterAttachmentRemoval()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var item = new DraftAttachment("a", "note.txt", "stage", "stage", "ready", Type: "file", AsFile: true);
        runtime.Store.UpdateComposerDraft("editor", draft => draft with { Attachments = [item] });
        var frozen = runtime.FreezeComposerInput("editor");
        runtime.RemoveComposerImage("editor", item.Id);
        var current = runtime.WriteComposerText("editor", "later input");
        var model = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1"), "model").ForCompact("", false, (text, _) => text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(frozen, "c", model, Token));
        var after = runtime.ReadComposerDraft("editor");
        Assert.Equal(current.Revision, after.Revision);
        Assert.Equal("later input", after.Text);
        Assert.Empty(after.Attachments);
    }

    [Fact]
    public async Task FrozenImportWaitsThenAcceptsImageAndAtomicallyClearsOnlyFrozenDraft()
    {
        var paths=DesktopRuntimeTests.Paths(); await using var runtime=new DesktopRuntime(paths);
        string source=Path.Combine(paths.Root,"picked.png"); await File.WriteAllBytesAsync(source,[137,80,78,71,13,10,26,10,1],Token);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async (staged,directory,token)=>
        { entered.SetResult(); await finish.Task.WaitAsync(token); string path=Path.Combine(directory,"ready.png"); File.Copy(staged,path); return new(path,"picked.png",1,1); });
        runtime.WriteComposerText("new","sent"); await runtime.AddComposerImagesAsync("new",[source],Token); await entered.Task.WaitAsync(Token);
        var frozen=runtime.FreezeComposerInput("new");
        await using var server=new LoopbackProviderServer(async(stream,token)=>
        { await LoopbackProviderServer.HeadersAsync(stream,token); await LoopbackProviderServer.WriteAsync(stream,"data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",token); });
        var send=runtime.SendComposerInputAsync(frozen,"c",new(server.Endpoint,"model"),Token);
        Assert.False(send.IsCompleted); Assert.Equal(0,server.RequestCount);
        runtime.WriteComposerText("new","typed after tap"); finish.SetResult();
        var receipt=await send.WaitAsync(Token); Assert.True(await receipt.Run!.Acceptance.WaitAsync(Token));
        Assert.Equal("typed after tap",runtime.ReadComposerDraft("new").Text); Assert.Empty(runtime.ReadComposerDraft("new").Attachments);
        Assert.Equal(RunStatus.Completed,(await receipt.Run.Completion.WaitAsync(Token)).Status);
        var payload=runtime.Store.ReadSnapshot("c")!.Messages.Single(row=>row.Role==StoredMessageRole.User).Payload.Element;
        Assert.Equal("sent",payload.GetProperty("text").GetString()); Assert.Single(payload.GetProperty("images").EnumerateArray());
        Assert.Equal("processing",frozen.Attachments[0].State);
    }

    [Fact]
    public async Task PreparedFileUsesBoundedImmutableTextWithoutReadingSourceAtSend()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        string source = Path.Combine(paths.Root, "notes.txt");
        await File.WriteAllTextAsync(source, new string('x', 500_001), Token);
        await runtime.AddComposerFilesAsync("new", [source], Token);
        while (runtime.ReadComposerDraft("new").Attachments.Single().State == "processing") await Task.Delay(5, Token);
        var item = runtime.ReadComposerDraft("new").Attachments.Single();
        Assert.Equal("file", item.Type); Assert.Equal(500_000, item.Text!.Length);
        File.Delete(source); File.Delete(item.StagedPath);
        await using var server = new LoopbackProviderServer(async (stream, token) =>
        {
            await LoopbackProviderServer.HeadersAsync(stream, token);
            await LoopbackProviderServer.WriteAsync(stream, "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
        });
        var receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("new"), "file-chat", new(server.Endpoint, "model"), Token);
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        using var wire = System.Text.Json.JsonDocument.Parse((await server.NextRequestAsync(Token)).Body);
        string content = wire.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Equal("\n\n--- File: notes.txt ---\n" + new string('x', 500_000), content);
        Assert.Empty(runtime.ReadComposerDraft("new").Attachments);
        var payload = runtime.Store.ReadSnapshot("file-chat")!.Messages.Single(row => row.Role == StoredMessageRole.User).Payload.Element;
        Assert.Equal("", payload.GetProperty("text").GetString());
        Assert.Empty(payload.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public async Task ClipboardStreamStagesOwnedBytesAndRejectsCancelledOrOversizedInputWithoutPhantomDraft()
    {
        var paths = DesktopRuntimeTests.Paths(); await using var runtime = new DesktopRuntime(paths);
        runtime.ConfigureImagePreparer((source, directory, token) => Task.FromResult(new PreparedDraftImage(source, "Clipboard.png", 1, 1)));
        using var bytes = new MemoryStream([1, 2, 3, 4]);
        await runtime.AddComposerImageAsync("paste-owner", "Clipboard.png", bytes, Token);
        while (runtime.ReadComposerDraft("paste-owner").Attachments.Single().State == "processing") await Task.Delay(5, Token);
        var item = runtime.ReadComposerDraft("paste-owner").Attachments.Single();
        Assert.Equal("ready", item.State); Assert.Equal("Clipboard.png", item.FileName);
        Assert.StartsWith(Path.Combine(paths.Root, "media", "drafts"), item.StagedPath);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(item.StagedPath, Token));
        Assert.True(bytes.CanRead);
        using var tooLarge = new MemoryStream(new byte[20 * 1024 * 1024 + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => runtime.AddComposerImageAsync("oversized", "large.png", tooLarge, Token));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        using var cancelled = new MemoryStream([1]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.AddComposerImageAsync("cancelled", "cancel.png", cancelled, cancel.Token));
        Assert.Empty(runtime.ReadComposerDraft("oversized").Attachments); Assert.Empty(runtime.ReadComposerDraft("cancelled").Attachments);
        Assert.Single(Directory.GetDirectories(Path.Combine(paths.Root, "media", "drafts")));
    }

    [Fact]
    public async Task FailedImportDuringSendKeepsTextAndAllAttachmentsForRetry()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async (_, _, token) =>
        {
            await finish.Task.WaitAsync(token);
            throw new InvalidDataException("failed during preparation");
        });
        runtime.WriteComposerText("new", "read both");
        string file = Path.Combine(paths.Root, "notes.txt");
        await File.WriteAllTextAsync(file, "notes", Token);
        await runtime.AddComposerFilesAsync("new", [file], Token);
        using var bytes = new MemoryStream([1, 2, 3]);
        await runtime.AddComposerImageAsync("new", "photo.png", bytes, Token);
        var send = runtime.SendComposerInputAsync(runtime.FreezeComposerInput("new"), "c",
            new(new Uri("http://127.0.0.1:1"), "model"), Token,
            () => throw new InvalidDataException("unexpected partial submission"));
        Assert.False(send.IsCompleted);
        finish.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => send);
        Assert.Empty(runtime.Store.ReadConversations());
        var draft = runtime.ReadComposerDraft("new");
        Assert.Equal("read both", draft.Text);
        Assert.Collection(draft.Attachments, file => Assert.Equal("ready", file.State),
            image => Assert.Equal("failed", image.State));
        Assert.All(draft.Attachments, item => Assert.True(File.Exists(item.StagedPath)));
    }

    [Fact]
    public async Task FrozenSendCannotResurrectARemovedReadyAttachment()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        string file = Path.Combine(paths.Root, "notes.txt");
        await File.WriteAllTextAsync(file, "notes", Token);
        runtime.WriteComposerText("new", "read this");
        await runtime.AddComposerFilesAsync("new", [file], Token);
        while (runtime.ReadComposerDraft("new").Attachments.Single().State == "processing")
            await Task.Delay(5, Token);
        var frozen = runtime.FreezeComposerInput("new");
        var attachment = Assert.Single(frozen.Attachments);
        Assert.Equal("ready", attachment.State);
        runtime.RemoveComposerImage("new", attachment.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendComposerInputAsync(frozen, "c",
            new(new Uri("http://127.0.0.1:1"), "model"), Token,
            () => throw new InvalidDataException("unexpected stale submission")));
        Assert.Empty(runtime.Store.ReadConversations());
        Assert.Empty(runtime.ReadComposerDraft("new").Attachments);
        Assert.Equal("read this", runtime.ReadComposerDraft("new").Text);
    }

    [Fact]
    public async Task FailedAdmissionRollsBackDraftConsumptionAndPreservesReadyArtifact()
    {
        var paths=DesktopRuntimeTests.Paths(); await using var runtime=new DesktopRuntime(paths);
        string media=Path.Combine(paths.Root,"media"); Directory.CreateDirectory(media); string image=Path.Combine(media,"image.png"); await File.WriteAllTextAsync(image,"artifact",Token);
        runtime.Store.UpdateComposerDraft("new",draft=>draft with { Text="sent",Attachments=[new("a","image.png",image,image,"ready")] });
        using(var raw=SqliteStorageSchemaTests.Open(paths.Database)) SqliteStorageSchemaTests.Sql(raw,"CREATE TRIGGER draft_fail BEFORE UPDATE ON composer_drafts BEGIN SELECT RAISE(ABORT,'injected'); END");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(()=>runtime.SendComposerInputAsync(runtime.FreezeComposerInput("new"),"c",new(new Uri("http://127.0.0.1:1"),"model"),Token));
        Assert.Empty(runtime.Store.ReadConversations()); Assert.Equal("sent",runtime.ReadComposerDraft("new").Text);
        Assert.Single(runtime.ReadComposerDraft("new").Attachments); Assert.Equal("artifact",await File.ReadAllTextAsync(image,Token));
    }

    [Fact]
    public async Task ExitDuringImportPreservesProcessingAndReopenDoesNotStartUntilOwnerOpen()
    {
        var paths = DesktopRuntimeTests.Paths();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.ConfigureImagePreparer(async (source, directory, token) =>
            {
                entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new(source, "source.png", 1, 1);
            });
            using var bytes = new MemoryStream([1, 2, 3]);
            await runtime.AddComposerImageAsync("resume-owner", "source.png", bytes, Token);
            await entered.Task.WaitAsync(Token);
        }
        await using var reopened = new DesktopRuntime(paths); int starts = 0;
        reopened.ConfigureImagePreparer((source, directory, token) =>
        {
            Interlocked.Increment(ref starts); return Task.FromResult(new PreparedDraftImage(source, "source.png", 1, 1));
        });
        Assert.Equal("processing", reopened.ReadComposerDraft("resume-owner").Attachments.Single().State);
        Assert.Equal(0, starts);
        reopened.OpenComposerDraft("different-owner"); Assert.Equal(0, starts);
        reopened.OpenComposerDraft("resume-owner");
        while (reopened.ReadComposerDraft("resume-owner").Attachments.Single().State == "processing") await Task.Delay(5, Token);
        Assert.Equal(1, starts); Assert.Equal("ready", reopened.ReadComposerDraft("resume-owner").Attachments.Single().State);
    }

    [Fact]
    public async Task CancelWaitingSendKeepsImportRunningAndRestoredImportsStayDormantUntilOpen()
    {
        var paths=DesktopRuntimeTests.Paths();
        await using var runtime=new DesktopRuntime(paths);
        string source=Path.Combine(paths.Root,"picked.png"); await File.WriteAllTextAsync(source,"bytes",Token);
        var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ConfigureImagePreparer(async(staged,directory,token)=>{ await finish.Task.WaitAsync(token); return new(staged,"picked.png",1,1); });
        await runtime.AddComposerImagesAsync("new",[source],Token);
        using var cancel=new CancellationTokenSource();
        var send=runtime.SendComposerInputAsync(runtime.FreezeComposerInput("new"),"c",new(new Uri("http://127.0.0.1:1"),"model"),cancel.Token);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>send);
        Assert.Equal("processing",Assert.Single(runtime.ReadComposerDraft("new").Attachments).State);
        finish.SetResult();
        while(runtime.ReadComposerDraft("new").Attachments[0].State=="processing") await Task.Delay(5,Token);
        Assert.Equal("ready",runtime.ReadComposerDraft("new").Attachments[0].State); Assert.Empty(runtime.Store.ReadConversations());
    }
}
