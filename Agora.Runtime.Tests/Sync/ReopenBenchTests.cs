using Agora.Execution.Sync;
using Agora.Storage;
using Agora.Runtime.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class ReopenBenchTests
{
    private static string? DirectoryName => Environment.GetEnvironmentVariable("AGORA_REOPEN_LAB");
    public static bool Enabled => !string.IsNullOrWhiteSpace(DirectoryName) &&
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() && LinuxKeyringTests.Enabled);

    [Fact(SkipUnless = nameof(Enabled), Skip = "Requires paired Android JVM test")]
    public async Task Exchange()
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
        string step = Read("step").Trim();
        bool seed = step == "seed";
        int count = int.Parse(Read("roots").Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(count, 1, PeerInventory.PageSize);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var f = new StoreFixture(lab, reopen: true);
        using var sync = new PeerSyncService(f.Store, lab);
        long open = clock.ElapsedMilliseconds;
        sync.ExchangeFailed += error => Send("failed-" + step, error.ToString());
        if (seed)
        {
            await sync.InviteAsync("127.0.0.1");
            await Wait(() => sync.Invitation != null || !sync.Enabled);
            Assert.NotNull(sync.Invitation);
            Send("invitation", sync.Invitation);
            await Await("comparison");
            await Wait(() => sync.Comparison != null || !sync.Enabled);
            Assert.Equal(sync.Comparison, Read("comparison"));
            sync.Confirm(true);
            await Await("pair");
            for (int i = 0; i < count; i++)
                f.Seed(Read("pair"), "test " + i, new string('a', 256 * 1024));
        }
        else
        {
            if (step == "changed")
            {
                var pair = Read("pair");
                var target = f.Store.SharedSync(pair).OrderBy(kv => kv.Value, StringComparer.Ordinal).First();
                f.Branch(pair, reply: "offline change", conversationId: target.Key);
                Assert.Null(f.Store.SyncProofs.Read(pair, target.Value));
                Assert.Equal(count - 1, f.Store.SharedSync(pair).Values.Count(root =>
                    f.Store.SyncProofs.Read(pair, root)?.Length == 320));
            }
            await sync.ResumeAsync();
        }
        await Wait(() => sync.Status == "Waiting for phone" || !sync.Enabled);
        Assert.True(sync.Enabled);
        Send("ready-" + step, count.ToString());
        await Await("result-" + step);
        await Wait(() => sync.Status is "Synced" or "Some chats pending" || !sync.Enabled);
        Assert.False(File.Exists(Path.Combine(lab, "failed-" + step)));
        Assert.True(sync.Enabled);
        Send("desktop-" + step, "desktopOpenMs=" + open + " status=" + sync.Status);
    }
}
