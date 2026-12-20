using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Directional, pair-private memo of acknowledged encodings. No message or media bytes.
// A fresh manifest and authorization are still required, including after a restart.
internal sealed class RunCheckpoint(string? directory, string root, bool sent)
{
    private const int LimitBytes = 512 * 1024;
    private string FileName => root + (sent ? ".sent.ack" : ".received.ack");
    private byte[] Key
    {
        get
        {
            var key = Convert.FromHexString(root);
            Check(key.Length == 32 && Hex(key) == root);
            return key;
        }
    }

    private byte[]? confirmedEdit;
    internal bool Matches(byte[] edit) => confirmedEdit != null && Same(confirmedEdit, edit);

    internal Dictionary<string, RunJournal.Need> Load()
    {
        confirmedEdit = null;
        if (directory is null) return [];
        try
        {
            var key = Key;
            var path = Path.Combine(directory, FileName);
            if (!File.Exists(path) || new FileInfo(path).Length is < 33 or > LimitBytes ||
                File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return [];
            var data = File.ReadAllBytes(path);
            var body = data[..^32];
            Check(Same(Hash(body), data[^32..]));
            var record = ArrayOf(Decode(body, true), 5);
            Expect(record[..3], new object[] { 5, key, sent });
            var edit = Bytes(record[3]);
            var entries = ArrayOf(record[4]);
            Check(entries.Length <= 4096);
            var result = new Dictionary<string, RunJournal.Need>();
            foreach (var item in entries)
            {
                var row = ArrayOf(item, 3);
                result[Hex(Bytes(row[0]))] = new(Hex(Bytes(row[1])), Number(row[2]));
            }
            confirmedEdit = edit;
            return result;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { return []; }
    }

    internal void Confirm(byte[] edit, Dictionary<string, RunJournal.Need> entries)
    {
        if (directory is null || Matches(edit)) return;
        try
        {
            Directory.CreateDirectory(directory);
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            var body = Pack(new object[] { 5, Key, sent, Bytes(edit), entries.Select(e => new object[] {
                Convert.FromHexString(e.Key), Convert.FromHexString(e.Value.Hash), e.Value.Length }).ToArray() }, true);
            Check(body.Length + 32 <= LimitBytes);
            string tmp = Path.Combine(directory, $"ack-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(body);
                    file.Write(Hash(body));
                    file.Flush(true);
                }
                File.Move(tmp, Path.Combine(directory, FileName), true);
            }
            finally { File.Delete(tmp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { /* A lost checkpoint only costs another encode. */ }
    }
}
