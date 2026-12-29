using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderKeyVaultTests
{
    private const string Probe = "OpenAI";
    private readonly MemoryProviderKeyVault vault = new();

    public static bool WindowsIntegrationEnabled => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("AGORA_TEST_WINDOWS_VAULT") == "1";

    [Fact(Skip = "Requires opt-in to isolated Windows credentials", SkipUnless = nameof(WindowsIntegrationEnabled))]
    public void WindowsCredentialRoundTrip()
    {
        var isolated = new WindowsProviderKeyVault($"AgoraDesktop.Test.{Guid.NewGuid():N}.");
        try
        {
            Assert.Null(isolated.Get(Probe));
            isolated.Set(Probe, "first");
            Assert.True(isolated.Has(Probe));
            Assert.Equal("first", isolated.Get(Probe));
            isolated.Set(Probe, "second");
            Assert.Equal("second", isolated.Get(Probe));
            isolated.Set(Probe, "");
            Assert.False(isolated.Has(Probe));
        }
        finally { isolated.Delete(Probe); }
    }

    [Fact]
    public async Task ConcurrentScopesRetainCaseInsensitiveReplacementAndRemoval()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, 32).Select(async i =>
        {
            await start.Task;
            for (int j = 0; j < 64; j++)
            {
                var target = (i % 2 == 0 ? "Voice" : "Provider") + i + "." + j;
                vault.Set(target, "initial");
                vault.Set(target.ToLowerInvariant(), "updated");
                Assert.Equal("updated", vault.Get(target.ToUpperInvariant()));
                if (j % 2 == 0) vault.Set(target, null);
                else vault.Delete(target.ToUpperInvariant());
                Assert.Null(vault.Get(target));
            }
        }).ToArray();
        vault.Set(Probe, "retained");
        start.SetResult();
        await Task.WhenAll(workers);
        Assert.Equal("retained", vault.Get(Probe));
    }

    [Fact]
    public void RoundTripStoresAndReadsTheKey()
    {
        vault.Set(Probe, "sk-test-12345");
        Assert.Equal("sk-test-12345", vault.Get(Probe));
        Assert.NotNull(vault.Get(Probe));
    }

    [Fact]
    public void SettingAnEmptyKeyRemovesTheEntry()
    {
        vault.Set(Probe, "sk-test-12345");
        vault.Set(Probe, "");
        Assert.Null(vault.Get(Probe));
    }

    [Fact]
    public void AProviderWithoutAKeyReadsAsNull()
    {
        var missing = "AgoraDesktopVaultProbeMissing" + Guid.NewGuid().ToString("N");
        Assert.Null(vault.Get(missing));
    }

    [Fact]
    public void KeysSurviveAReplacement()
    {
        vault.Set(Probe, "first");
        vault.Set(Probe, "second");
        Assert.Equal("second", vault.Get(Probe));
    }
}
