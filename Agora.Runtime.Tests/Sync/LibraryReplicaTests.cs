using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using NativeLibrary = System.Collections.Generic.Dictionary<int, byte[]>;

namespace Agora.Runtime.Tests.Sync;

public class LibraryReplicaTests
{
    private static string Folder() => Directory.CreateDirectory(Path.Combine(TestStorage.Root, Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void DesignCasesBothOrdersReplayAndResolution()
    {
        using var input = GetType().Assembly.GetManifestResourceStream("sync-library-cases.json")!;
        var cases = JsonNode.Parse(input)!["cases"]!.AsArray();
        Assert.Equal(10, cases.Count);
        string[] fields = ["life", "title", "template", "name", "description", "body"];
        foreach (var item in cases)
        {
            Dictionary<int, string>? Record(string key) => item![key]?.AsObject().ToDictionary(
                p => Array.IndexOf(fields, p.Key), p => p.Value!.GetValue<string>());
            var initial = Record("A1")!;
            var seed = new LibraryReplica().Write(0, initial, "A1");
            Dictionary<int, string>? Edit(string key)
            {
                if (Record(key) is not { } changes) return null;
                var result = new Dictionary<int, string>(initial);
                foreach (var (k, v) in changes) result[k] = v;
                return result;
            }
            var a = seed.Write(0, Edit("A2"), "A2");
            var b = seed.Write(1, Edit("B1"), "B1");
            var merged = a.Join(b);
            Assert.Equal(new long[] { 2, 1 }, merged.Clock);
            foreach (var x in new[] { merged, b.Join(a).Join(seed).Join(b), merged.Join(merged) })
            {
                foreach (var (key, expected) in item!["expectedFields"]!.AsObject())
                    Assert.Equal(expected!.AsArray().Select(v => v!.GetValue<string>()),
                        x.Fields[Array.IndexOf(fields, key)].Select(d => (d.Actor == 0 ? "A" : "B") + d.Counter));
                var resolved = x.Write(1, initial, "B2", true).Join(a).Join(b);
                Assert.Equal(new[] { "B2" }, resolved.Values(0));
            }
        }
    }
    private sealed class Owner : ILibraryOwner
    {
        internal string Body = "one";
        internal int Reads;
        internal bool Blocked;
        public void Isolate(int kind, HashSet<string> names) => Blocked = names.Count > 0;
        public LibraryItem[] Items(int kind) => [new("active", Body, () =>
        {
            Reads++;
            return new NativeLibrary { [5] = Encoding.UTF8.GetBytes(Body) };
        })];
        public void Publish(int kind, string key, NativeLibrary? before, NativeLibrary? after)
        {
            Assert.Equal(Body, Encoding.UTF8.GetString(before![5]));
            Body = Encoding.UTF8.GetString(after![5]);
        }
    }
    [Fact]
    public void IncrementalAckClearConflictAndRestart()
    {
        var owner = new Owner();
        var codec = new LibraryCodec(Folder(), [1, new byte[32], 4, new byte[32], new byte[32]], 4);
        var journal = new LibraryJournal(codec, 0, owner);
        journal.Scan();
        var first = Assert.Single(journal.Page());
        var rev = journal.Revision(first);
        journal.Scan();
        Assert.Equal(1, owner.Reads);
        owner.Body = "two";
        journal.Scan();
        journal.Ack(first.Id, rev);
        var next = Assert.Single(journal.Page());
        journal.Ack(first.Id, journal.Revision(next));
        var opened = new LibraryJournal(codec, 0, owner);
        Assert.Empty(opened.Page());
        var lost = Assert.Single(next.State.Values(5));
        File.Delete(codec.PathOf(lost));
        Assert.Single(opened.RepairRequests());
        journal.Reoffer(opened.RepairRequests());
        Assert.Equal(next.Id, Assert.Single(journal.Page()).Id);
        Assert.Equal(lost, codec.Put(1, Encoding.UTF8.GetBytes(owner.Body)));
        Assert.Empty(opened.RepairRequests());
        var body = new Dictionary<int,string> { [5] = codec.Put(1, "remote"u8.ToArray()) };
        var remote = first.State.Write(1, body, codec.Life(body));
        var review = opened.Receive(first.Id, remote);
        Assert.True(owner.Blocked);
        var versions = LibraryReview.Describe(opened, review, 0, 1).Options;
        Assert.Equal([LibrarySource.Local, LibrarySource.Peer], versions.Select(o => o.Source));
        Assert.Equal(["two", "remote"], versions.Select(o => o.Fields[LibraryField.Content]));
        var restart = new LibraryJournal(codec, 0, owner);
        restart.Resolve(Assert.Single(restart.Reviews()), codec.Life(body));
        Assert.False(owner.Blocked);
        Assert.Equal("remote", owner.Body);
        Assert.ThrowsAny<Exception>(() => restart.Resolve(review, codec.Life(body)));
        owner.Body = "";
        restart.Scan();
        Assert.Empty(restart.Page());
        var clear = Assert.Single(restart.Reviews());
        Assert.True(LibraryReview.Describe(restart, clear, 0, 1).Options.Last().Clear);
        restart.Resolve(clear, restart.Choices(clear).Last());
        Assert.Equal("", owner.Body);
        Assert.Equal(0, Assert.Single(restart.Page()).Phase);
    }

    [Fact]
    public async Task CollisionSurvivesRestartAndRenameLeavesTheLocalCopyUntouched()
    {
        await using var runtime = new Agora.Execution.DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Skills.Create("existing.md", "local");
        var dir = Folder();
        var codec = new LibraryCodec(dir, [1, new byte[32], 2, new byte[32], new byte[32]], 2);
        var owner = new LibraryNative(runtime, dir);
        var j = new LibraryJournal(codec, 0, owner);
        j.Scan();
        var fields = new Dictionary<int, string>
        {
            [3] = codec.Put(1, "EXISTING.md"u8.ToArray()),
            [4] = codec.Put(1, []),
            [5] = codec.Put(1, "remote"u8.ToArray())
        };
        string id = new('e', 64);
        var state = new LibraryReplica().Write(1, fields, codec.Life(fields));
        Assert.Equal(2, j.Receive(id, state).Phase);
        Assert.Empty(runtime.Skills.SkillCatalog());
        Assert.Equal("local", runtime.Skills.Read("existing.md"));
        var restarted = new LibraryJournal(codec, 0, owner);
        var options = LibraryReview.Describe(restarted, Assert.Single(restarted.Reviews()), 0, 1).Options;
        Assert.Equal("EXISTING.md", options.First().Name);
        Assert.Equal(LibrarySource.Peer, options.First().Source);
        Assert.True(options.Last().Deleted);
        Assert.False(LibraryReview.ValidRename(2, "NUL.md"));
        Assert.True(LibraryReview.ValidRename(2, "other.md"));
        restarted.Resolve(Assert.Single(restarted.Reviews()), codec.Life(fields), "other.md");
        restarted.Receive(id, state);
        Assert.Equal("remote", runtime.Skills.Read("other.md"));
        Assert.Equal(2, runtime.Skills.AvailableFiles().Count());
        Assert.ThrowsAny<Exception>(() => codec.Parse(new string('f', 64), codec.State(id, state)));
    }

    [Fact]
    public void ConsentIsBilateralAndRetirementInvalidatesOldJournal()
    {
        var a = new LibraryGrants(Folder(), new Owner());
        var b = new LibraryGrants(Folder(), new Owner());
        string pair = new('a',64);
        a.Set(pair, 4, true);
        Assert.Empty(a.Agree(pair, 0, a.Controls(pair), b.Controls(pair)));
        b.Set(pair, 4, true);
        var left = a.Controls(pair);
        var right = b.Controls(pair);
        Assert.Empty(a.Agree(pair, 0, left, right));
        Assert.Empty(b.Agree(pair, 1, right, left));
        var j = Assert.Single(a.Agree(pair, 0, a.Controls(pair), b.Controls(pair)));
        a.Set(pair, 4, false);
        a.Set(pair, 4, true);
        Assert.ThrowsAny<Exception>(() => a.Guarded(j, () => 1));
        Assert.Empty(b.Agree(pair, 1, b.Controls(pair), a.Controls(pair)));
        Assert.Equal(1, b.Status(pair, 4));
        Assert.Null(b.Controls(pair)[3][1]);
    }

    [Fact]
    public void PeerWithdrawalDuringHandshakeKeepsOneStableProposalAcrossRestart()
    {
        string dir = Folder(), pair = new('a', 64);
        var a = new LibraryGrants(dir, new Owner());
        var b = new LibraryGrants(Folder(), new Owner());
        a.Set(pair, 4, true);
        b.Set(pair, 4, true);
        var original = a.Controls(pair);
        Assert.Empty(a.Agree(pair, 0, original, b.Controls(pair)));
        b.Set(pair, 4, false);
        Assert.Empty(a.Agree(pair, 0, a.Controls(pair), b.Controls(pair)));
        var pending = a.Controls(pair);
        Assert.NotEqual((byte[])original[3][0]!, (byte[])pending[3][0]!);
        Assert.Null(pending[3][1]);
        a = new LibraryGrants(dir, new Owner());
        for (int i = 0; i < 5; i++)
        {
            Assert.Empty(a.Agree(pair, 0, a.Controls(pair), b.Controls(pair)));
            Assert.Equal(Wire.Pack(pending), Wire.Pack(a.Controls(pair)));
            Assert.Equal(1, a.Status(pair, 4));
            Assert.Equal(0, b.Status(pair, 4));
        }
        b.Set(pair, 4, true);
        var right = b.Controls(pair);
        Assert.Empty(a.Agree(pair, 0, pending, right));
        Assert.Empty(b.Agree(pair, 1, right, pending));
        Assert.Single(a.Agree(pair, 0, a.Controls(pair), b.Controls(pair)));
        Assert.Equal(2, a.Status(pair, 4));
        a.Set(pair, 4, false);
        Assert.Equal(0, a.Status(pair, 4));
    }
}
