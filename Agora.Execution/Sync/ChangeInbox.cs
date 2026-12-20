using System.Buffers.Binary;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// At most one uncommitted transfer per pair. A prefix is only a cache. A fresh
// authorized manifest must request and authenticate every byte used after restart.
internal sealed class ChangeInbox : IDisposable
{
    internal const string Name = "incoming.runs";
    private readonly FileStream file;
    private readonly string path;
    private bool complete;

    public ChangeInbox(string directory, byte[] root, RunJournal journal)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, Name);
        Check(!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint));
        if (File.Exists(path)) Check(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var missing = journal.Missing().ToDictionary(n => n.Hash);
            var header = new byte[32];
            long keep = 0;
            if (file.Length >= 32 && file.Length <= RunJournal.JournalLimit + 4 * 4096 + 32)
            {
                file.ReadExactly(header);
                if (Same(header, root))
                {
                    keep = 32;
                    var prefix = new byte[4];
                    while (file.Length - file.Position >= 4)
                    {
                        file.ReadExactly(prefix);
                        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
                        if (length <= 0 || length > TreeLimit || length > file.Length - file.Position) break;
                        var data = new byte[length];
                        file.ReadExactly(data);
                        if (!missing.Remove(Hex(Hash(data)), out var need) || need.Length != length) break;
                        journal.Receive(need, data);
                        keep = file.Position;
                    }
                }
            }
            file.SetLength(keep);
            file.Position = keep;
            if (keep == 0) file.Write(root);
        }
        catch { file.Dispose(); throw; }
    }

    public void Append(byte[] data)
    {
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        file.Write(prefix);
        file.Write(data);
    }

    public void Checkpoint() => file.Flush(true);
    public void Complete() => complete = true;

    public void Dispose()
    {
        file.Dispose();
        if (complete) File.Delete(path);
    }
}
