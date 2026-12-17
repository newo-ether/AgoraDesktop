using Agora.Execution.Sync;
using Agora.Runtime.Sync;
using Xunit;
using static Agora.Execution.Sync.Wire;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerMediaTests
{
    [Fact]
    public void InterruptedTransferResumesOnlyAfterTheLastVerifiedChunk()
    {
        const int size = PeerProtocol.Chunk;
        var part = new byte[size];
        var hashes = new[] { Hash(part), Hash(part), Hash([2]) };
        using var stream = new MemoryStream();
        stream.Write(part);
        stream.Write(part);
        stream.WriteByte(1);
        Assert.Equal(2, PeerProtocol.VerifyPrefix(stream, size * 2 + 1, hashes));
        Assert.Equal(size * 2, stream.Length);
        stream.Position = size + 2;
        stream.WriteByte(2);
        Assert.Equal(1, PeerProtocol.VerifyPrefix(stream, size * 2 + 1, hashes));
        Assert.Equal(size, stream.Length);
        stream.Write(part);
        stream.WriteByte(2);
        Assert.Equal(3, PeerProtocol.VerifyPrefix(stream, size * 2 + 1, hashes));
    }

    [Fact]
    public void SignedTreeKeepsLocalPathsPrivateAndRequiresExplicitScope()
    {
        var root = PeerIdentity.Random();
        var run = new SyncRun(new string('1', 64), null, 2, 1, 2);
        var message = new SyncMessage(new string('2', 64), null, run.Id, 0, 0, 4, 1, new string('a', 1100000), null, "{}");
        var file = new SyncBlob(new string('3', 64), 42, "private-path");
        var chat = new SyncChat(Hex(root), "Tree", [run], [message], true, [file]);
        var body = TextPayload.Serialize(chat);
        Assert.False(body.AsSpan().IndexOf("private-path"u8) >= 0);
        var parsed = TextPayload.Parse(body, root, true);
        Assert.Equal(file with { Path = "" }, Assert.Single(parsed.Blobs!));
        Assert.Equal(message, Assert.Single(parsed.Messages));
        Assert.Throws<InvalidDataException>(() => TextPayload.Parse(body, root));
        Assert.Throws<InvalidDataException>(() => TextPayload.Serialize(chat with { Full = false }));
        Assert.Throws<InvalidDataException>(() => TextPayload.Serialize(chat with { Blobs = [file, file] }));
    }
}
