using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Xunit;

namespace Agora.Runtime.Tests.Sync;

public sealed class RunJournalTests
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
            var bytes = sent.Records[item.Hash];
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
                foreach (var need in before.Missing().Take(2)) inbox.Append(sent.Records[need.Hash]);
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
                inbox.Append(sent.Records.Values.First());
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
        var damaged = journal.Records[need.Hash].ToArray();
        damaged[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => receiver.Receive(need, damaged));
        Assert.Equal(2, receiver.Missing().Length);
        var cached = RunJournal.Open(manifest, Root, Graph(2));
        Assert.Empty(cached.Available);
        Assert.Equal(chat.Blobs, cached.Materialize().Blobs);
    }
}
