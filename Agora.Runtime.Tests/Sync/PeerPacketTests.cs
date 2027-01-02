using Agora.Execution.Sync;
using Xunit;
using static Agora.Execution.Sync.Wire;

namespace Agora.Runtime.Tests.Sync;

public sealed class PeerPacketTests
{
    [Fact]
    public void RestartBeforeReceiptRestoresOnlyRouteFields()
    {
        var prior = PeerIdentity.Create("192.0.2.1").Item1 with { Target = "host.example", SyncNewChats = true };
        var interrupted = prior with { Address = "Tailcat", Target = null, Tunnel = "fixture",
            Rollback = new(prior.Address, prior.Target, prior.Tunnel) };
        var restored = PeerProfileFile.Recover(interrupted with { Enabled = false });
        Assert.Equal(prior with { Enabled = false }, restored);
        Assert.Equal("Tailcat", PeerProfileFile.Recover(interrupted with { Rollback = null }).Address);
    }

    [Fact]
    public void LocalSocketAndPhoneTargetsAreIndependent()
    {
        Assert.True(PeerSyncService.ValidBinding("192.0.2.1", "host.example:443"));
        Assert.True(PeerSyncService.ValidBinding("[2001:db8::4]:39454", "[2001:db8::5]"));
        Assert.False(PeerSyncService.ValidBinding("host.example", ""));
        Assert.True(PeerSyncService.ValidBinding("Tailcat", ""));
        Assert.False(PeerSyncService.ValidBinding("Tailcat", "example.com"));
        foreach (var invalid in new[] { "https://host.example/", "http://host.example", "host.example:65536",
            "host.example:0", "host.example:+12", "192.168.001.1", "::1", "[::]", "[fe80::1]",
            "[::ffff:192.0.2.10]", "0.0.0.0", "tc" + new string('x', 120), "127.0.0.1" })
            Assert.False(PeerSyncService.ValidBinding("192.0.2.2", invalid));
        var profile = PeerIdentity.Create("192.0.2.1").Item1;
        using var identity = new PeerIdentity(profile);
        Assert.Equal(1, identity.Invitation(42)[0]);
        Assert.Equal(2, identity.Invitation(42, "tc" + new string('x', 100))[0]);
        using var extended = new PeerIdentity(profile with { Target = "host.example:443" });
        var invite = extended.Invitation(42);
        Assert.Equal(3, invite[0]);
        Expect(invite[5], new object?[][] { ["host.example", 443] });
    }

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
