using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ConchCryptoTests
{
    [Fact]
    public void NativeProviderMatchesRfc7748AliceBobVector()
    {
        using var alice = ExecutionPlatform.Current.NewKeyPair(Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"),
            Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"));
        var expected = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");
        Assert.Equal(expected, alice.Derive(Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f")));
    }
    [Fact]
    public void GeneratedKeysAgreeAndRejectLowOrderPeer()
    {
        using var first = ExecutionPlatform.Current.NewKeyPair(); using var second = ExecutionPlatform.Current.NewKeyPair();
        Assert.Equal(first.Derive(second.PublicKey), second.Derive(first.PublicKey));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => first.Derive(new byte[32]));
    }
}
