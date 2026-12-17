using Agora.Execution.Sync;
using Xunit;
using static Agora.Execution.Sync.Wire;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerPacketTests
{
    [Theory]
    [InlineData("811801")]
    [InlineData("9fff")]
    [InlineData("810000")]
    [InlineData("81a0")]
    [InlineData("81c000")]
    [InlineData("815affffffff")]
    [InlineData("811bffffffffffffffff")]
    public void RejectMalformedFrames(string hex) =>
        Assert.Throws<InvalidDataException>(() => Decode(Convert.FromHexString(hex)));

    [Fact]
    public void EnforceSizesAndDepth()
    {
        Assert.Throws<InvalidDataException>(() => Decode(Enumerable.Repeat((byte)129, 20).ToArray()));
        Assert.Throws<InvalidDataException>(() => Decode(new byte[Limit + 1]));
        Assert.Throws<InvalidDataException>(() => Encode(new string('x', 4097)));
    }

    [Fact]
    public void JoinBindsTheInvitationAndBothKeys()
    {
        using var inviter = new PeerIdentity(PeerIdentity.Create("127.0.0.1").Item1);
        using var candidate = new PeerIdentity(PeerIdentity.Create("127.0.0.1").Item1);
        var invite = inviter.Invitation(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        var nonce = PeerIdentity.Random();
        var proof = candidate.Sign(Domain("join", Hash(Pack(invite)), candidate.Keys, nonce));
        object?[] join = [3, invite[3], candidate.Keys, nonce, proof];
        var enrollment = inviter.Join(invite, join);
        Assert.NotNull(enrollment.Profile.Roster);
        Assert.Throws<InvalidDataException>(() => inviter.Join(inviter.Invitation(1), join));
        proof[1] ^= 1;
        Assert.Throws<InvalidDataException>(() => inviter.Join(invite, join));
    }

    [Fact]
    public void HistoryDoesNotAcceptLiveOrInertData()
    {
        byte[] root = PeerIdentity.Random();
        Assert.Throws<InvalidDataException>(() => TextPayload.Parse(Encode(8, 1), root));
        Assert.Throws<InvalidDataException>(() => TextPayload.Parse(Encode(0, root, "demo", Array.Empty<object>(),
            Array.Empty<object>()), root));
    }
}
