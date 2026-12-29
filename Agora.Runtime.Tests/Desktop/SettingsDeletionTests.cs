using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class SettingsDeletionTests
{
    private static DesktopRuntime Create() => new(DesktopRuntimeTests.Paths(), providerVault: new MemoryProviderKeyVault());

    [Fact]
    public async Task ProviderConfirmationDoesNotFollowRecreationOrAChangedKey()
    {
        await using var runtime = Create();
        IProviderCatalogEditor catalog = runtime;
        const string name = "OpenAI";
        runtime.SetProviderKey(name, "original");
        var definition = runtime.GetProvider(name)!;
        var old = catalog.PrepareDeletion(definition);
        runtime.DeleteProvider(name);
        runtime.SaveProvider(definition);
        runtime.SetProviderKey(name, "replacement");
        Assert.False(await old.TryCommitAsync());
        Assert.Equal("replacement", runtime.GetProviderKey(name));
        var replaced = catalog.PrepareDeletion(definition);
        runtime.SetProviderKey(name, "changed");
        Assert.False(await replaced.TryCommitAsync());
        Assert.Equal("changed", runtime.GetProviderKey(name));
        var latest = catalog.PrepareDeletion(definition);
        runtime.SaveVoice(false, new("new", "New", "SYSTEM"), null);
        Assert.True(await latest.TryCommitAsync());
        Assert.Null(runtime.GetProvider(name));
        Assert.Null(runtime.GetProviderKey(name));
        Assert.False(await latest.TryCommitAsync());
        Assert.Single(runtime.ReadVoice(false).Profiles);
    }

    [Fact]
    public async Task ProviderConfirmationDoesNotCancelOrRemoveAnotherAccount()
    {
        using var http = new HttpClient();
        DeepSeekAccount SignedIn(string token)
        {
            var store = new MemoryOAuthCredentialStore();
            store.Write(new JsonObject { ["token"] = token }.ToJsonString());
            return new(store, http, "1.0.0", "https://example.invalid");
        }
        await using var runtime = Create();
        const string name = DeepSeekAccount.ProviderDisplayName;
        runtime.SetAccountsForTest(deepSeek: SignedIn("first"));
        var old = ((IProviderCatalogEditor)runtime).PrepareDeletion(runtime.GetProvider(name)!);
        var second = SignedIn("second");
        runtime.SetAccountsForTest(deepSeek: second);
        Assert.False(await old.TryCommitAsync());
        Assert.NotNull(runtime.GetProvider(name));
        Assert.Same(second, runtime.GetAccount(name));
        Assert.True(second.State.SignedIn);
    }

    [Fact]
    public async Task VoiceConfirmationOnlyAppliesToTheCapturedDirectionAndCredentialRevision()
    {
        await using var runtime = Create();
        IVoiceProfiles voices = runtime;
        var profile = new VoiceProfile("same", "Speech", "CLOUD", "openai", "custom", "https://example.invalid/v1", "demo");
        runtime.SaveVoice(false, profile, "original");
        var old = voices.PrepareDeletion(false, profile);
        runtime.DeleteVoice(false, profile.Id);
        runtime.SaveVoice(false, profile, "replacement");
        Assert.False(await old.TryCommitAsync());
        var changed = voices.PrepareDeletion(false, profile);
        runtime.SaveVoice(false, profile, "changed");
        Assert.False(await changed.TryCommitAsync());
        Assert.True(runtime.HasVoiceKey(false, profile));
        var latest = voices.PrepareDeletion(false, profile);
        runtime.SaveVoice(true, profile, "output");
        Assert.True(await latest.TryCommitAsync());
        Assert.False(runtime.HasVoiceKey(false, profile));
        Assert.True(runtime.HasVoiceKey(true, profile));
    }

    [Fact]
    public async Task ShellConfirmationRejectsReusedDefinitionsAndProtocolChanges()
    {
        await using var runtime = Create();
        var devices = runtime.ShellDevices;
        var conch = new ConchServerConfiguration("id", "Local", new("https://example.invalid/"));
        var ssh = new SshServerConfiguration("id", "Local", "example.invalid", 22, "user", "SHA256:fixture");
        runtime.SaveConch(conch, "old");
        var old = devices.PrepareDeletion(devices.Read().Single());
        runtime.RemoveConch(conch.Id);
        runtime.SaveConch(conch, "replacement");
        Assert.False(await old.TryCommitAsync());
        Assert.True(runtime.HasConchSession(conch.Id));
        var replaced = devices.PrepareDeletion(devices.Read().Single());
        runtime.SaveSsh(ssh, "old", replaceProtocol: true);
        Assert.False(await replaced.TryCommitAsync());
        var stale = devices.PrepareDeletion(devices.Read().Single());
        runtime.SaveSsh(ssh, "changed");
        Assert.False(await stale.TryCommitAsync());
        Assert.True(runtime.HasSshSession(ssh.Id));
        var latest = devices.PrepareDeletion(devices.Read().Single());
        runtime.SaveSsh(ssh with { Id = "other", Name = "Other" });
        Assert.True(await latest.TryCommitAsync());
        Assert.Equal("other", Assert.Single(runtime.SshConfigurations).Id);
        Assert.False(runtime.HasSshSession(ssh.Id));
    }

    [Fact]
    public async Task ServerRemovalChecksThePersistedRowInsideTheSettingsTransaction()
    {
        await using var runtime = Create();
        var server = new ConchServerConfiguration("id", "Original", new("https://example.invalid/"));
        runtime.SaveConch(server);
        var deletion = runtime.ShellDevices.PrepareDeletion(runtime.ShellDevices.Read().Single());
        runtime.Settings.Update(root => root["conchServers"]![0]!["name"] = "Replaced");
        var before = runtime.Settings.Read().Json;
        Assert.False(await deletion.TryCommitAsync());
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Single(runtime.ConchConfigurations);
    }

    [Fact]
    public async Task McpConfirmationIsInvalidAfterRemoveAndSaveOfTheSameInstance()
    {
        var token = TestContext.Current.CancellationToken;
        await using var runtime = Create();
        var settings = runtime.McpServers;
        var server = new McpServerConfiguration("id", "MCP", new("https://example.invalid/"));
        await runtime.SaveMcpAsync(server, token);
        var old = settings.PrepareDeletion(settings.Read().Single());
        await runtime.RemoveMcpAsync(server.Id, token);
        await runtime.SaveMcpAsync(server, token);
        Assert.False(await old.TryCommitAsync());
        Assert.Same(server, Assert.Single(runtime.McpConfigurations));
        var latest = settings.PrepareDeletion(settings.Read().Single());
        var competing = settings.PrepareDeletion(settings.Read().Single());
        var results = await Task.WhenAll(Task.Run(latest.TryCommitAsync, token), Task.Run(competing.TryCommitAsync, token));
        Assert.Single(results, committed => committed);
        Assert.Empty(runtime.McpConfigurations);
        Assert.Equal(0, runtime.Settings.Read().Element.GetProperty("mcpServers").GetArrayLength());
    }
}
