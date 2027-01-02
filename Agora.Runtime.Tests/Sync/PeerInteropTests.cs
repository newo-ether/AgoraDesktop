using Agora.Execution.Sync;
using Agora.Storage;
using Agora.Runtime.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerInteropTests
{
    // Only the bridge is synthetic. Exercise the real candidate listener, nonce,
    // TLS, both signing identities, profile commit, shutdown and restart.
    private sealed class LocalBridge : PeerTunnel
    {
        internal override Task<int> Listen(string profile, int port, byte[] nonce, byte[] output)
        {
            Assert.True(profile is "" or "synthetic");
            Array.Fill(nonce, (byte)17);
            var address = "tc" + port.ToString("D5") + new string('x', 95);
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { "synthetic", address }).CopyTo(output, 0);
            return Task.FromResult(1);
        }
        internal override void Stop(byte[] key) { }
    }

    private static string? DirectoryName => Environment.GetEnvironmentVariable("AGORA_SYNC_LAB_DIR");
    public static bool Enabled => !string.IsNullOrWhiteSpace(DirectoryName) &&
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() && LinuxKeyringTests.Enabled);

    [Fact(SkipUnless = nameof(Enabled), Skip = "Requires paired Android JVM test")]
    public async Task PairForkRestartAndReplay()
    {
        string lab = DirectoryName!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        async Task Wait(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(50, ct);
        }
        void Send(string key, string data)
        {
            var path = Path.Combine(lab, key);
            File.WriteAllText(path + ".tmp", data);
            File.Move(path + ".tmp", path);
        }
        string Read(string key)
        {
            for (int attempt = 0;; attempt++)
                try { return File.ReadAllText(Path.Combine(lab, key)); }
                catch (IOException) when (attempt < 20) { Thread.Sleep(20); }
        }
        Task Await(string key) => Wait(() => File.Exists(Path.Combine(lab, key)));
        // Only coordination files need to cross the WSL mount. Exercise SQLite on native storage.
        using var f = new StoreFixture(TestStorage.Root);
        await using var runtime = new Agora.Execution.DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Skills.Create("desktop.md", "tool\r\n中", " 中文\r\n🙂 ");
        runtime.Skills.Create("A.md", "body");
        string pair;
        using (var sync = new PeerSyncService(f.Store, lab, runtime) { TunnelBridge = Environment.GetEnvironmentVariable("AGORA_TEST_TAILCAT") == "1" ? null : new LocalBridge() })
        {
            sync.ExchangeFailed += error => Send("failed", error.ToString());
            await sync.InviteAsync(Environment.GetEnvironmentVariable("AGORA_TEST_TAILCAT") == "1" ? "Tailcat" : "127.0.0.1");
            await Wait(() => sync.Invitation != null || !sync.Enabled);
            Assert.NotNull(sync.Invitation);
            Send("invitation", sync.Invitation);
            await Await("comparison");
            await Wait(() => sync.Comparison != null || !sync.Enabled);
            Assert.Equal(sync.Comparison, Read("comparison"));
            sync.Confirm(true);
            await Await("pair");
            pair = Read("pair");
            Assert.True(sync.Paired);
            Assert.Empty(sync.Shared());
            string root = f.Seed(pair, reply: "First answer ![pixel](shell://Local%20Windows/D:/pixel.png)");
            string pixel = Path.Combine(Directory.CreateDirectory(Path.Combine(runtime.Paths.Root, "markdown-media")).FullName, "pixel.png");
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+bWQAAAABJRU5ErkJggg==";
            File.WriteAllBytes(pixel, Convert.FromBase64String(png));
            sync.Answers!.Publish(f.Local(pair).Messages.Single(m => m.Role == Agora.Storage.StoredMessageRole.Model).Id,
                "shell://Local%20Windows/D:/pixel.png", 1, 0, pixel);
            Send("pixel", png);
            foreach (int category in Enumerable.Range(1, 4)) sync.Libraries!.Set(pair, category, true);
            if (Environment.GetEnvironmentVariable("AGORA_TEST_TAILCAT") != "1")
            {
                using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                port.Start();
                var number = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
                port.Stop();
                var previousShares = sync.Shared();
                var device = sync.PhoneTag;
                var local = "127.0.0.1:" + number;
                var target = "192.0.2.8:" + number;
                await sync.ChangeRouteAsync(local, target, pair);
                await Wait(() => sync.Invitation != null);
                Send("cancelled-route", sync.Invitation!);
                sync.CancelRoute();
                Assert.Equal("127.0.0.1", sync.Address);
                await sync.ChangeRouteAsync(local, target, pair);
                await Wait(() => sync.Invitation != null);
                Send("new-route", sync.Invitation!);
                await Await("verified-route");
                Assert.Equal(local, sync.Address);
                Assert.Equal(target, sync.Target);
                Assert.Equal(device, sync.PhoneTag);
                Assert.Equal(previousShares, sync.Shared());
                await sync.ChangeRouteAsync("Tailcat", "", pair);
                await Wait(() => sync.Invitation != null);
                Send("tunnel-route", sync.Invitation!);
                await Await("tunnel-verified");
                Assert.Equal("Tailcat", sync.Address);
                await Wait(() => sync.Status == "Waiting for phone");
                await sync.ChangeRouteAsync(local, target, pair);
                await Wait(() => sync.Invitation != null);
                Send("return-route", sync.Invitation!);
                await Await("return-verified");
                Assert.Equal(local, sync.Address);
                Assert.Equal(device, sync.PhoneTag);
                Assert.Equal(previousShares, sync.Shared());
            }
            Send("root", root);
            string chatId = f.Store.SyncConversationId(pair, root)!;
            foreach (string reason in new[] { "sharing", "busy" })
            {
                await Await(reason);
                await Wait(() => sync.Details(chatId)?.Failure == reason);
                var details = sync.Details(chatId)!;
                Assert.Null(details.LastSynced);
                Assert.Equal(reason == "sharing", details.CanRetry);
                Send(reason + "-checked", "ok");
            }
            await Await("offline");
            Assert.Equal(1048576, runtime.Memories.Read("paired.md").Length);
            Assert.Equal("", runtime.ActiveMemory.Read("active_memory.md"));
            Assert.Contains(runtime.ReadSystemPrompts(), p => p.Title == "paired");
            var pairedFile = runtime.Memories.ReadFile("paired.md");
            runtime.Memories.Save(pairedFile, pairedFile with { Content = "changed" });
            Assert.NotNull(sync.Details(chatId)?.LastSynced);
            Assert.Null(sync.Details(chatId)?.Failure);
            Assert.Equal("Synced", sync.Details(chatId)?.Status);
            sync.Stop();
            f.Branch(pair);
            f.Check(pair, 2, 4, "desktop branch");
        }
        using var resumed = new PeerSyncService(f.Store, lab, runtime);
        Assert.True(resumed.Paired);
        Assert.False(resumed.Enabled);
        resumed.ExchangeFailed += error => Send("failed", error.ToString());
        await resumed.ResumeAsync();
        await Wait(() => resumed.Status == "Waiting for phone" || !resumed.Enabled);
        Assert.True(resumed.Enabled);
        Send("reconnect", "ready");
        await Await("digest");
        Assert.Equal("changed", runtime.Memories.Read("renamed.md"));
        f.Check(pair, 3, 6, "desktop branch");
        var snapshot = f.Snapshot(pair);
        var template = runtime.ReadSystemPromptDefinition(runtime.ReadSystemPrompts().Single(p => p.Title == "paired").Id);
        var projection = Agora.Execution.PromptTemplate.Compile(template.Element, Agora.Execution.PromptTemplate.Values(
            DateTimeOffset.Now, "model", runtime.ActiveMemory.Read("active_memory.md"), runtime.Skills.SkillCatalog(), runtime.Memories.Catalog()));
        Assert.Equal(Read("cache-check"), projection.System);
        Assert.Equal(Read("digest"), Wire.Hex(Wire.Hash(TextPayload.Serialize(snapshot))));
        Assert.Equal(2, snapshot.Messages.Count(m => m.Text == "same input"));
        Assert.Contains(snapshot.Messages, m => m.Text == "phone branch");
        await Await("replayed");
        f.Check(pair, 3, 6, "desktop branch");
        var libraries = resumed.Libraries!;
        foreach (int category in Enumerable.Range(1, 4)) Assert.Equal(1, libraries.Status(pair, category));
        Assert.Equal("tool\r\n中", runtime.Skills.Read("desktop.md"));
        Send("regrant", "ready");
        await Await("regranted");
        Assert.Single(runtime.ReadSystemPrompts(), p => p.Title == "paired");
        Assert.Equal(["A.md", "offline.md"], runtime.Skills.List().Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal("tool\r\n中", runtime.Skills.Read("offline.md"));
        Assert.Equal(["Z.md", "renamed.md"], runtime.Memories.List().Select(x => x.Name).Order(StringComparer.Ordinal));
        foreach (int category in Enumerable.Range(1, 4)) Assert.Null(libraries.Review(pair, category));
        foreach (int category in Enumerable.Range(1, 4)) libraries.Set(pair, category, false);
        Send("desktop-stopped", "ok");
        await Await("phone-waiting");
        foreach (int category in Enumerable.Range(1, 4))
        {
            Assert.Equal(0, libraries.Status(pair, category));
            libraries.Set(pair, category, true);
        }
        Send("desktop-enabled", "ok");
        await Await("both-active");
        foreach (int category in Enumerable.Range(1, 4)) Assert.Equal(2, libraries.Status(pair, category));
        Assert.Equal(["A.md", "offline.md"], runtime.Skills.List().Select(x => x.Name).Order(StringComparer.Ordinal));
        Send("reverse", "ready");
        await Await("phone-root");
        var reverse = f.Store.ExportSync(pair).Single(c => c.Root == Read("phone-root"));
        Assert.Equal(3, reverse.Messages.Count);
        Assert.Contains(reverse.Messages, m => m.Text == "private worker history");
        Assert.Contains("child goal", reverse.Members!.Single(m => m.Parent == reverse.Root).Plan);
        Assert.Contains("phone task", reverse.Members!.Single(m => m.Id == reverse.Root).Plan);
        Assert.Contains("clearGoal", reverse.Snapshots!.Values.Single());
        Assert.Single(f.Store.ReadAgents(f.Store.SyncConversationId(pair, reverse.Root)!));
        Assert.Contains(reverse.Messages, m => m.Text == "手机发起的会话");
        var history = RichFixture(lab);
        Assert.True(f.Store.ApplySync(pair, history, allowPendingMedia: true));
        var owner = f.Store.ReadSnapshot(f.Store.SyncConversationId(pair, reverse.Root)!)!.Messages
            .Single(row => row.Payload.Element.GetProperty("text").GetString()!.StartsWith("second answer"));
        var video = resumed.Answers!.Pull(owner.Id, "/home/agora/clip.mp4", 3, 0, CancellationToken.None);
        var user = f.Store.ReadSnapshot(owner.ConversationId)!.Messages.Single(row => row.Role == StoredMessageRole.User);
        Assert.Null(f.Store.AnswerMediaBinding(pair, user.Id));
        var attachment = resumed.Answers.UserVideo(user.Id, 0, CancellationToken.None, cachedOnly: false);
        Assert.Equal(2, resumed.Answers.Page().Length);
        Send("tree", history.Root);
        var received = Assert.IsType<string>(await attachment.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(Enumerable.Range(0, 310001).Select(i => (byte)(i % 197)).ToArray(), File.ReadAllBytes(received));
        Assert.Equal(received, await resumed.Answers.UserVideo(user.Id, 0, CancellationToken.None, cachedOnly: true));
        var videoPath = Assert.IsType<string>(await video.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(Enumerable.Range(0, 833311).Select(i => (byte)(i % 239)).ToArray(), File.ReadAllBytes(videoPath));
        Assert.Equal(videoPath, await resumed.Answers.Pull(owner.Id, "/home/agora/clip.mp4", 3, 0, CancellationToken.None));
        Assert.Empty(resumed.Answers.Page());
        await Await("pending-file");
        string pending = Read("pending-file");
        var partial = f.Store.ExportSyncRoot(pair, pending, null, allowPendingMedia: true)!;
        Assert.Equal(2, partial.Messages.Count);
        Assert.Empty(Assert.Single(partial.Blobs!).Path);
        Assert.Contains(partial.Messages, m => m.Detail?.Contains("  /private/trace/phone  ") == true);
        Assert.Contains(partial.Messages, m => m.Detail?.Contains("Phone fixture") == true);
        Send("pending-checked", "ok");
        await Await("pending-growth");
        partial = f.Store.ExportSyncRoot(pair, pending, null, allowPendingMedia: true)!;
        Assert.Equal(4, partial.Messages.Count);
        Assert.Contains(partial.Messages, m => m.Text == "second turn");
        Assert.Empty(Assert.Single(partial.Blobs!).Path);
        Send("pending-growth-checked", "ok");
        await Await("files");
        string phoneRoot = Read("files");
        var phone = f.Store.ExportSyncRoot(pair, phoneRoot, null, allowPendingMedia: true)!;
        Assert.Equal(4, phone.Messages.Count);
        var file = Assert.Single(phone.Blobs!);
        Assert.Equal(Wire.Hex(Wire.Hash(File.ReadAllBytes(file.Path))), file.Hash);
        Assert.Equal(800031, file.Size);
        Assert.Contains(phone.Messages, m => m.Detail?.Contains("toolResult") == true);
        var updated = f.Store.ExportSyncRoot(pair, history.Root, null, allowPendingMedia: true)!;
        Assert.Contains(updated.Messages, m => m.Text == "after first delivery");
        Assert.Equal(2, updated.Runs.Count);
        Assert.Equal(6, updated.Messages.Count);
        Assert.Equal(history.Blobs!.Single().Hash, Assert.Single(updated.Blobs!).Hash);
        Send("verified", "ok");
        await Await("repeat-tree");
        Assert.Equal(6, f.Store.ExportSyncRoot(pair, history.Root)!.Messages.Count);
        Assert.Equal(file.Path, Assert.Single(f.Store.ExportSyncRoot(pair, phoneRoot)!.Blobs!).Path);
        string initial = Read("root");
        var original = f.Store.FullSync(pair).Single(e => e.Value == initial).Key;
        await Wait(() => resumed.ChatStatus(original) == "Synced");
        var delivered = resumed.Details(original);
        Assert.NotNull(delivered?.LastSynced);
        resumed.Retry(original);
        Assert.Equal(delivered, resumed.Details(original));
        f.Branch(pair, "continuous test", "automatic response", "desktop branch", original);
        await Wait(() => resumed.ChatStatus(original) == "Some chats pending");
        Assert.Equal(delivered.LastSynced, resumed.Details(original)?.LastSynced);
        Send("added", "ok");
        await Await("continuous");
        await Wait(() => resumed.ChatStatus(original) == "Synced");

        // Simultaneous introductions require more than one bounded inventory in both directions.
        var before = f.Store.SharedSync(pair).Values.ToHashSet();
        var pages = Enumerable.Range(0, 129).Select(i => f.Seed(pair, $"desktop page {i}")).ToArray();
        Send("desktop-pages", string.Join("\n", pages));
        await Await("phone-pages");
        var incoming = Read("phone-pages").Split('\n');
        Assert.Equal(129, incoming.Length);
        var grants = f.Store.SharedSync(pair);
        Assert.Equal(before.Count + 258, grants.Count);
        Assert.Equal(before.Concat(pages).Concat(incoming).Order(), grants.Values.Order());
        Assert.Contains(f.Store.ExportSyncRoot(pair, incoming[^1])!.Messages, m => m.Text == "phone page 128");
        var conversation = f.Store.ReadSnapshot(original)!.Conversation;
        Assert.True(f.Store.TryUpdateTitle(original, conversation.Title, "Managed title",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Send("metadata", "ready");
        await Await("offline-edit");
        await Wait(() => resumed.Status == "Synced");
        var item = (await resumed.ManagedChatsAsync(pair)).Single(x => x.Root == initial);
        await resumed.ManageAsync(pair, item, PeerAction.Trash);
        Send("deleted", "ok");
        await Await("trashed");
        var trashed = (await resumed.ManagedChatsAsync(pair)).Single(x => x.Root == initial);
        Assert.True(trashed.Deleted > 0);
        Assert.False(resumed.LifecyclePending(initial));
        var restored = await resumed.ManageAsync(pair, trashed, PeerAction.Restore);
        Assert.NotNull(restored);
        Send("restored", resumed.Shared()[restored]);
        await Await("restored-ok");
        await resumed.ManageAsync(pair, trashed, PeerAction.Purge);
        Send("purge", "ok");
        await Await("purge-ok");
        int count = resumed.Shared().Count;
        var priorRoot = resumed.Shared()[restored];
        await resumed.SetChatSyncAsync(pair, restored, false);
        Assert.Null(f.Store.ExportSyncRoot(pair, priorRoot));
        await resumed.SetChatSyncAsync(pair, restored, true);
        Assert.Equal(priorRoot, resumed.Shared()[restored]);
        await resumed.UnshareAsync(restored);
        await resumed.SetChatSyncAsync(pair, restored, true);
        Send("desktop-renewal", resumed.Shared()[restored]);
        await Await("phone-renewal");
        Assert.Equal(Read("phone-renewal"), resumed.Shared()[restored]);
        Assert.Equal(count, resumed.Shared().Count);
        // A real SQLite -> TLS -> Room backfill, followed by a one-Run reply in reverse.
        var large = LargeFixture();
        Assert.True(f.Store.ApplySync(pair, large, allowPendingMedia: true));
        Send("large-root", large.Root);
        await Await("large-reply");
        var merged = f.Store.ExportSyncRoot(pair, large.Root, null, allowPendingMedia: true)!;
        Assert.Equal(129, merged.Runs.Count);
        Assert.Equal(258, merged.Messages.Count);
        Assert.Contains(merged.Messages, m => m.Text == "small delta");
        Assert.Equal(128, merged.Messages.Count(m => m.Text.Length == 1024 * 1024));
        resumed.Forget();
        Assert.False(resumed.Paired);
        Assert.Empty(f.Store.SharedSync(pair));
        Send("relink", f.Store.ShareSync(new string('b', 64), restored));
        Send("done", "ok");
    }

    private static SyncChat LargeFixture()
    {
        static string Id() => Wire.Hex(PeerIdentity.Random());
        var runs = new List<SyncRun>();
        var messages = new List<SyncMessage>();
        var body = new string('x', 1024 * 1024);
        for (int i = 0; i < 128; i++)
        {
            string run = Id(), input = Id();
            runs.Add(new(run, runs.LastOrDefault()?.Id, 2, i * 2, i * 2 + 1));
            messages.Add(new(input, messages.LastOrDefault()?.Id, run, 0, 0, 4, i * 2, $"question {i}", null, "{}"));
            messages.Add(new(Id(), input, run, 1, 1, 4, i * 2 + 1, body, "test", """{"thoughts":"exact"}"""));
        }
        return new SyncChat(Id(), "Large", runs, messages, true, []);
    }

    private static SyncChat RichFixture(string lab)
    {
        static string Id() => Wire.Hex(PeerIdentity.Random());
        string run = Id(), input = Id(), tool = Id(), result = Id();
        string file = Path.Combine(lab, "test-media.bin");
        var data = Enumerable.Range(0, 833311).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(file, data);
        string hash = Wire.Hex(Wire.Hash(data));
        var detail = $$"""{"images":["agora-media:{{hash}}"]}""";
        var call = """{"kind":"tool","segments":[{"type":"tool","toolName":"demo","toolCallId":"c1","toolArgs":"{\"path\":\"/private/trace/demo\"}","toolTarget":"Desktop fixture","toolResult":"done","toolState":"succeeded"}]}""";
        var response = """{"kind":"result","segments":[{"type":"tool","toolCallId":"c1","toolResult":"done"}]}""";
        var answer = $$"""{"thoughts":"Thinking","segments":[{"type":"tool","toolCallId":"c1","toolRoundId":"{{tool}}"}]}""";
        return new SyncChat(Id(), "Full tree", [new(run, null, 2, 1, 6)],
            [new(input, null, run, 0, 0, 4, 1, "test", null, detail),
             new(tool, input, run, 1, 1, 4, 2, "", null, call),
             new(result, tool, run, 2, 0, 4, 3, "done", null, response),
             new(Id(), result, run, 3, 1, 4, 4, "answer", "GPT 6.3 Astra", answer)],
            true, [new(hash, data.Length, file)]);
    }
}
