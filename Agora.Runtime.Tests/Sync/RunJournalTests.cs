using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class RunJournalTests(ITestOutputHelper output)
{
    private static string Id(int index) => index.ToString("x64");
    private static readonly byte[] Root = Convert.FromHexString(Id(0));
    private static SyncChat Graph(int n)
    {
        var runs = Enumerable.Range(1, n).Select(i =>
            new SyncRun(Id(i), i == 1 ? null : Id(i - 1), 2, i, i + 1)).ToArray();
        var rows = Enumerable.Range(1, n).Select(i =>
            new SyncMessage(Id(i + 10000), i == 1 ? null : Id(i + 9999), Id(i), 0, 0, 4, i,
                "  trace /private/example  🙂  ", null, """{"thoughts":"  /tmp/example  "}""")).ToArray();
        return new SyncChat(Id(0), "Journal", runs, rows, true, []);
    }

    [Fact]
    public void DeltaUsesDurableFactsAndStagesOutOfOrderReplay()
    {
        var source = Graph(260);
        var sent = RunJournal.Capture(source);
        var manifest = sent.Manifest();
        Assert.Equal(manifest, RunJournal.Capture(source with {
            Messages = source.Messages.Reverse().ToArray(), Runs = source.Runs.Reverse().ToArray()
        }).Manifest());
        var receiver = RunJournal.Open(manifest, Root, Graph(130));
        Assert.Equal(130, receiver.Missing().Length);
        foreach (var item in receiver.Missing().Reverse())
        {
            Assert.Throws<InvalidDataException>(() => receiver.Materialize());
            var bytes = sent.Record(item.Hash);
            receiver.Receive(item, bytes);
            receiver.Receive(item, bytes);
        }
        var restored = receiver.Materialize();
        Assert.Equal(TextPayload.Serialize(source), TextPayload.Serialize(restored));
        Assert.Empty(RunJournal.Open(manifest, Root, restored).Missing());
        Assert.Single(RunJournal.Open(RunJournal.Capture(Graph(261)).Manifest(), Root, restored).Missing());
    }

    [Fact]
    public void InterruptedPageReusesOnlyVerifiedRecordsFromThisRoot()
    {
        var sent = RunJournal.Capture(Graph(4));
        var directory = Directory.CreateTempSubdirectory("agora-journal-");
        string path = Path.Combine(directory.FullName, ChangeInbox.Name);
        try
        {
            RunJournal Open() => RunJournal.Open(sent.Manifest(), Root, null);
            var before = Open();
            using (var inbox = new ChangeInbox(directory.FullName, Root, before))
            {
                foreach (var need in before.Missing().Take(2)) inbox.Append(sent.Record(need.Hash));
                inbox.Checkpoint();
            }
            using (var file = File.Open(path, FileMode.Append)) file.Write([0, 0, 0, 5, 9]);
            var after = Open();
            using (new ChangeInbox(directory.FullName, Root, after)) Assert.Equal(2, after.Missing().Length);
            using (var file = File.OpenWrite(path)) { file.Position = 36; file.WriteByte(0); }
            var corrupted = Open();
            using (var inbox = new ChangeInbox(directory.FullName, Root, corrupted))
            {
                Assert.Equal(4, corrupted.Missing().Length);
                inbox.Append(sent.Record(Open().Missing().First().Hash));
            }
            var foreign = Open();
            using (var inbox = new ChangeInbox(directory.FullName, Convert.FromHexString(Id(3)), foreign))
            {
                Assert.Equal(4, foreign.Missing().Length);
                inbox.Complete();
            }
            Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); directory.Delete(); }
    }

    [Fact]
    public void RejectsCorruptOrForeignChangesAndPreservesUnavailableFileIdentities()
    {
        var chat = Graph(2) with { Blobs = [new SyncBlob(Id(6000), -1, "")] };
        var journal = RunJournal.Capture(chat);
        var manifest = journal.Manifest();
        Assert.Throws<InvalidDataException>(() => RunJournal.Open(manifest, Convert.FromHexString(Id(1)), chat));
        var receiver = RunJournal.Open(manifest, Root, null);
        var need = receiver.Missing()[0];
        var damaged = journal.Record(need.Hash).ToArray();
        damaged[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => receiver.Receive(need, damaged));
        Assert.Equal(2, receiver.Missing().Length);
        var cached = RunJournal.Open(manifest, Root, Graph(2));
        Assert.Empty(cached.Available);
        Assert.Equal(chat.Blobs, cached.Materialize().Blobs);
    }

    [Fact]
    public void CheckpointUsesTheSameStrictUtf8AcrossBufferBoundaries()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var checkpoint = new RunCheckpoint(dir.FullName, Id(0), true);
            var source = Graph(1);
            var row = source.Messages.Single() with
            {
                Text = new string('a', 8191) + "🙂中",
                Detail = new string('中', 8192) + "尾"
            };
            source = source with { Messages = [row] };
            RunJournal.Capture(source).Confirm(checkpoint, Root);
            var r = source.Runs.Single();
            var wire = Wire.Pack(new object[] {
                new object?[] { Convert.FromHexString(r.Id), null, r.Status, r.StartedAt, r.EndedAt },
                new object[] { new object?[] {
                    Convert.FromHexString(row.Id), null, Convert.FromHexString(r.Id), row.Sequence,
                    row.Role, row.Status, row.Timestamp, Wire.Hash(Wire.Utf8.GetBytes(row.Text)),
                    row.Model, Wire.Hash(Wire.Utf8.GetBytes(row.Detail))
                } }
            }, true);
            Assert.True(checkpoint.Load().ContainsKey(Wire.Hex(Wire.Hash(wire))));
            Assert.Throws<System.Text.EncoderFallbackException>(() => RunJournal.Capture(source with {
                Messages = [row with { Text = row.Text + "\ud800" }]
            }, checkpoint));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LargeBackfillAndSingleAppendAfterRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            RunCheckpoint Checkpoint(bool sent) => new(dir.FullName, Id(0), sent);
            var trace = new string('x', 1024 * 1024);
            var original = Graph(128);
            var source = original with { Messages = original.Messages.Select(m => m with { Text = trace }).ToArray() };
            var sent = RunJournal.Capture(source, Checkpoint(true));
            var receiver = RunJournal.Open(sent.Manifest(), Root, null);
            Assert.True(receiver.Missing().Sum(n => n.Length) > 128L * 1024 * 1024);
            Assert.All(receiver.Pages(), page => Assert.True(page.Sum(n => n.Length) <= 4L * 1024 * 1024));
            foreach (var need in receiver.Missing().Reverse()) receiver.Receive(need, sent.Record(need.Hash));
            var restored = receiver.Materialize();
            Assert.Equal(source.Messages, restored.Messages);
            Assert.Empty(Checkpoint(true).Load());
            receiver.Confirm(Checkpoint(false), Root);
            Assert.Empty(Checkpoint(true).Load());
            sent.Confirm(Checkpoint(true), Root);
            var next = Graph(129);
            next = next with { Messages = [.. source.Messages, next.Messages.Last()] };
            var before = GC.GetAllocatedBytesForCurrentThread();
            var delta = RunJournal.Capture(next, Checkpoint(true));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            output.WriteLine($"ACK append allocated {allocated:N0} bytes");
            Assert.True(allocated < 8 * 1024 * 1024, $"ACK append allocated {allocated:N0} bytes");
            Assert.Equal(1, delta.EncodedCount);
            var request = RunJournal.Open(delta.Manifest(), Root, restored, Checkpoint(false));
            var only = Assert.Single(request.Missing());
            Assert.True(only.Length < 1024);
            request.Receive(only, delta.Record(only.Hash));
            Assert.Equal(next.Messages, request.Materialize().Messages);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AckNeverMasksSameTimestampDetailEditOrMissingLocalRun()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var checkpoint = new RunCheckpoint(dir.FullName, Id(0), true);
            var original = Graph(3);
            var sent = RunJournal.Capture(original);
            sent.Confirm(checkpoint, Root);
            Assert.Equal(0, RunJournal.Capture(original, checkpoint).EncodedCount);
            Assert.True(RunJournal.Open(sent.Manifest(), Root, original, checkpoint, Root).ConfirmedLocal);
            Assert.False(RunJournal.Open(sent.Manifest(), Root, original, checkpoint, Convert.FromHexString(Id(1))).ConfirmedLocal);
            Assert.False(RunJournal.Open(sent.Manifest(), Root, Graph(2), checkpoint, Root).ConfirmedLocal);
            var edit = original with { Messages = original.Messages.Select((m, i) =>
                i == 0 ? m with { Detail = "changed" } : m).ToArray() };
            var changed = RunJournal.Capture(edit, checkpoint);
            Assert.Equal(1, changed.EncodedCount);
            Assert.Single(RunJournal.Open(changed.Manifest(), Root, original, checkpoint).Missing());
            Assert.Equal(3, RunJournal.Open(sent.Manifest(), Root, null, checkpoint).Missing().Length);
            File.WriteAllBytes(dir.GetFiles().Single().FullName, new byte[100]);
            Assert.Equal(3, RunJournal.Capture(original, checkpoint).EncodedCount);
            var old = Wire.Decode(sent.Manifest(), true);
            old[0] = 4;
            Assert.Throws<InvalidDataException>(() => RunJournal.Open(Wire.Pack(old, true), Root, null));
        }
        finally { dir.Delete(true); }
    }
}
