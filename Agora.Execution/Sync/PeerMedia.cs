using Agora.Runtime.Sync;
using System.Security.Cryptography;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal sealed partial class PeerProtocol
{
    internal const int Chunk = 262144;
    private static int Size(long total, long offset) => (int)Math.Min(Chunk, total - offset);

    // A small signed edit commits to the exact bytes of a larger tree. Keep packet limits
    // unchanged even when a single tool response is larger than a transport frame.
    private async Task SendTree(byte[] id, byte[] body, Func<bool> allowed)
    {
        for (int offset = 0; offset < body.Length; offset += Chunk)
        {
            Check(allowed());
            await Send(10, id, offset, body.AsSpan(offset, Size(body.Length, offset)).ToArray());
        }
    }

    private async Task<byte[]> ReceiveTree(byte[] id, byte[] descriptor)
    {
        var header = ArrayOf(Decode(descriptor), 2);
        long length = Number(header[1]);
        Check(length is > 0 and <= TreeLimit);
        var body = new byte[length];
        for (int offset = 0; offset < body.Length; offset += Chunk)
        {
            var part = ArrayOf(await Next(), 4);
            Expect(part[0], 10);
            Expect(part[1], id);
            Expect(part[2], offset);
            Bytes(part[3], Size(length, offset)).CopyTo(body, offset);
        }
        Expect(Hash(body), Bytes(header[0]));
        return body;
    }

    private async Task<object?[]> ServeChanges(SyncChat chat, RunJournal journal, byte[] edit, Func<bool> allowed)
    {
        var files = (chat.Blobs ?? []).Where(f => f.Path.Length > 0).ToDictionary(f => f.Hash);
        while (true)
        {
            var request = await Next();
            if (Number(request[0]) == 14)
            {
                Expect(ArrayOf(request, 3)[1], edit);
                var changes = ArrayOf(request[2]);
                Check(changes.Length is > 0 and <= PeerInventory.PageSize);
                foreach (var value in changes)
                {
                    var key = Bytes(value);
                    var data = journal.Take(Hex(key));
                    await SendTree(key, data, allowed);
                }
                continue;
            }
            if (Number(request[0]) != 11) return request;
            var digest = Bytes(ArrayOf(request, 3)[2]);
            Expect(request, new object[] { 11, edit, digest });
            Check(allowed());
            if (!files.Remove(Hex(digest), out var blob)) throw Bad();
            progress?.Invoke(chat.Root, "Transferring attachments");
            await ServeFile(blob, edit, allowed);
        }
    }

    private async Task ServeFile(SyncBlob blob, byte[] edit, Func<bool> allowed)
    {
        var digest = Convert.FromHexString(blob.Hash);
        using var file = new FileStream(blob.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(file.Length == blob.Size);
        var hashes = new List<byte[]>();
        var buffer = new byte[Chunk];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (file.Position < blob.Size)
        {
            int count = Size(blob.Size, file.Position);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token);
            hash.AppendData(buffer, 0, count);
            hashes.Add(SHA256.HashData(buffer.AsSpan(0, count)));
        }
        Expect(hash.GetHashAndReset(), digest);
        var manifest = identity.Record(4, edit, PeerIdentity.Random(), digest, blob.Size, hashes.ToArray());
        var manifestId = Hash(Pack(manifest));
        await Send(7, manifest);
        var resume = ArrayOf(await Next(), 3);
        var start = Number(resume[2]);
        Expect(resume, new object[] { 12, manifestId, start });
        Check(start <= hashes.Count);
        file.Position = Math.Min(start * Chunk, blob.Size);
        for (int i = (int)start; i < hashes.Count; i++)
        {
            Check(allowed());
            var bytes = new byte[Size(blob.Size, file.Position)];
            await file.ReadExactlyAsync(bytes, token);
            Expect(Hash(bytes), hashes[i]);
            await Send(13, manifestId, i, bytes);
        }
    }

    internal static int VerifyPrefix(Stream stream, long size, byte[][] hashes)
    {
        stream.Position = 0;
        int index = 0;
        var buffer = new byte[Chunk];
        while (index < hashes.Length)
        {
            int count = Size(size, stream.Position);
            if (stream.Length - stream.Position < count) break;
            stream.ReadExactly(buffer.AsSpan(0, count));
            if (!Same(SHA256.HashData(buffer.AsSpan(0, count)), hashes[index]))
            {
                stream.Position -= count;
                break;
            }
            index++;
        }
        stream.SetLength(stream.Position);
        return index;
    }

    internal static void PruneIncoming(string directory, IReadOnlySet<string>? keep = null)
    {
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
        if (keep == null)
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.ack"))
            {
                if (file.Name.Length < 64 || file.Name[64..] is not (".received.ack" or ".sent.ack") ||
                    !file.Name[..64].All(char.IsAsciiHexDigitLower) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try { file.Delete(); }
                catch (IOException) { /* An active exchange may still own this checkpoint. */ }
            }
            try { File.Delete(Path.Combine(directory, ChangeInbox.Name)); }
            catch (IOException) { /* An active worker still owns this inbox. */ }
        }
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.part"))
        {
            if (file.Name.Length != 69 || !file.Name[..64].All(char.IsAsciiHexDigitLower) ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint) || keep?.Contains(file.Name) == true) continue;
            try { file.Delete(); }
            catch (IOException) { /* An exchange may still be unwinding after a pause. */ }
        }
    }

    private async Task<bool> ReceiveChanges(byte[] root, byte[] edit, byte[] manifest, Func<SyncChat, bool> apply)
    {
        var local = cached?.Invoke(Hex(root));
        var checkpoint = new RunCheckpoint(staging, Hex(root), sent: false);
        var journal = RunJournal.Open(manifest, root, local, checkpoint, edit);
        if (journal.ConfirmedLocal) return true;
        using (var inbox = journal.Missing().Length > 1 ? new ChangeInbox(staging ?? throw Bad(), root, journal) : null)
        {
            foreach (var page in journal.Pages())
            {
                await Send(14, edit, page.Select(n => Convert.FromHexString(n.Hash)).ToArray());
                foreach (var need in page)
                {
                    var key = Convert.FromHexString(need.Hash);
                    var data = await ReceiveTree(key, Encode(key, need.Length));
                    journal.Receive(need, data);
                    inbox?.Append(data);
                }
                inbox?.Checkpoint();
            }
            inbox?.Complete();
        }
        var history = journal.Materialize();
        if (!apply(history)) return false;
        var have = (local?.Blobs ?? []).Where(b => b.Path.Length > 0).Select(b => b.Hash).ToHashSet();
        var missing = history.Blobs!.Where(b => !have.Contains(b.Hash) && journal.Available.Contains(b.Hash)).ToArray();
        if (missing.Length > 0)
        {
            // History is already durable. The peer can resume interrupted file transfers independently.
            var received = await FetchFiles(history with { Blobs = missing }, edit,
                allowed: () => canReceiveFull?.Invoke(history.Root) == true);
            try
            {
                var ready = received.Blobs!.ToDictionary(b => b.Hash);
                if (!apply(history with { Blobs = history.Blobs!.Select(b => ready.GetValueOrDefault(b.Hash, b)).ToArray() }))
                    return false;
            }
            finally { foreach (var file in received.Blobs!) File.Delete(file.Path); }
        }
        if (history.Blobs!.Any(b => !journal.Available.Contains(b.Hash)))
            throw new Agora.Storage.SqliteConversationStore.SyncUnavailableException("Pending sync file.", "media");
        journal.Confirm(checkpoint, edit);
        return true;
    }

    private async Task<SyncChat> FetchFiles(SyncChat chat, byte[] edit, bool answers = false, Func<bool>? allowed = null)
    {
        if (chat.Blobs is not { Count: > 0 }) return chat;
        if (!answers) progress?.Invoke(chat.Root, "Transferring attachments");
        var directory = staging ?? throw Bad();
        if (answers) directory = Path.Combine(directory, "answers");
        Directory.CreateDirectory(directory);
        Check(!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint));
        PruneIncoming(directory, chat.Blobs.Select(b => b.Hash + ".part").ToHashSet());
        var result = new List<SyncBlob>();
        foreach (var blob in chat.Blobs)
        {
            token.ThrowIfCancellationRequested();
            if (allowed?.Invoke() == false) throw new OperationCanceledException("Sync grant retired.");
            string path = Path.Combine(directory, blob.Hash + ".part");
            if (File.Exists(path)) Check(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var digest = Convert.FromHexString(blob.Hash);
            file.Position = 0;
            if (file.Length != blob.Size || !Same(await SHA256.HashDataAsync(file, token), digest))
            {
                await Send(11, edit, digest);
                var packet = ArrayOf(await Next(), 2);
                Expect(packet[0], 7);
                var signed = ArrayOf(packet[1], 2);
                var manifest = ArrayOf(identity.Verified(signed), 6);
                var hashes = ArrayOf(manifest[5], (int)((blob.Size + Chunk - 1) / Chunk))
                    .Select(h => Bytes(h)).ToArray();
                Expect(manifest, new object[] { 4, edit, Bytes(manifest[2]), digest, blob.Size, hashes });
                byte[] id = Hash(Pack(signed));
                int index = VerifyPrefix(file, blob.Size, hashes);
                await Send(12, id, index);
                for (; index < hashes.Length; index++)
                {
                    var part = ArrayOf(await Next(), 4);
                    Expect(part[0], 13);
                    Expect(part[1], id);
                    Expect(part[2], index);
                    var bytes = Bytes(part[3], Size(blob.Size, file.Position));
                    Expect(Hash(bytes), hashes[index]);
                    if (allowed?.Invoke() == false) throw new OperationCanceledException("Sync grant retired.");
                    await file.WriteAsync(bytes, token);
                }
                file.Position = 0;
                Check(file.Length == blob.Size && Same(await SHA256.HashDataAsync(file, token), digest));
            }
            result.Add(blob with { Path = path });
        }
        return chat with { Blobs = result };
    }
}
