using System.Security.Cryptography;
using System.Text;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class LinuxKeyringTests
{
    public static bool Enabled => OperatingSystem.IsLinux() &&
        Environment.GetEnvironmentVariable("AGORA_TEST_LINUX_VAULT") == "isolated";

    [Fact(Skip = "Requires opt-in to an isolated Linux Secret Service", SkipUnless = nameof(Enabled))]
    public void ServiceSurvivesVaultReopenAndUsesOnlyTheSelectedScope()
    {
        string scope = $"AgoraDesktop.VaultTest.{Guid.NewGuid():N}.";
        var vault = new LinuxKeyring(scope);
        const string entry = "Test\u001f01";
        var other = new LinuxKeyring(scope + "other");
        try
        {
            Assert.Null(vault.Get(entry));
            vault.Set(entry, " ⇢\nfirst ");
            Assert.Equal(" ⇢\nfirst ", new LinuxKeyring(scope).Get(entry.ToLowerInvariant()));
            Assert.Null(other.Get(entry));
            vault.Set(entry, "第二个");
            Assert.Equal("第二个", vault.Get(entry));
            var input = Encoding.UTF8.GetBytes(new string('x', 8200));
            var protectedBytes = new LinuxRecordProtection(vault).Protect("peer/device.v1", input, true);
            var reopened = new LinuxRecordProtection(new LinuxKeyring(scope));
            Assert.Equal(input, reopened.Unprotect("peer/device.v1", protectedBytes));
            Assert.Throws<CryptographicException>(() => new LinuxRecordProtection(other)
                .Unprotect("peer/device.v1", protectedBytes));
            vault.Delete(entry);
            Assert.Null(vault.Get(entry));
        }
        finally
        {
            vault.Delete(entry);
            vault.Delete("peer/device.v1");
        }
    }

    [Fact]
    public void MissingKeyAndPlaintextCannotReplaceTheOriginalRecord()
    {
        var vault = new MemoryProviderKeyVault();
        var protector = new LinuxRecordProtection(vault);
        const string name = "oauth/a";
        var bytes = Encoding.UTF8.GetBytes("{\"token\":\"a fake credential for an isolated directory\"}");
        var data = protector.Protect(name, bytes, true);
        var second = protector.Protect(name, bytes, false);
        Assert.False(data.SequenceEqual(second));
        Assert.Equal(-1, data.AsSpan().IndexOf(bytes));
        Assert.Equal(bytes, protector.Unprotect(name, data));
        Assert.Throws<CryptographicException>(() => protector.Unprotect(name, bytes));
        Assert.Throws<CryptographicException>(() => protector.Unprotect(name, data[..10]));
        data[^1] ^= 1;
        Assert.Throws<AuthenticationTagMismatchException>(() => protector.Unprotect(name, data));
        vault.Set("oauth/b", vault.Get(name));
        Assert.Throws<AuthenticationTagMismatchException>(() => protector.Unprotect("oauth/b", second));
        vault.Delete(name);
        Assert.Throws<CryptographicException>(() => protector.Unprotect(name, second));
        Assert.Throws<CryptographicException>(() => protector.Protect(name, bytes, false));
        Assert.Null(vault.Get(name));
    }
}
