using System.Text;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;
using static Agora.Runtime.Tests.ShellToolFixture;

namespace Agora.Runtime.Tests;

public sealed class ShellCredentialTests
{
    [Fact]
    public async Task RestoredTargetsIncludeAllFiveConchHostsAndLocalWithoutExposingCredentials()
    {
        var paths = DesktopRuntimeTests.Paths();
        var servers = Enumerable.Range(1, 5).Select(i => new ConchServerConfiguration(
            "device-" + i, "Host " + i, new Uri($"https://host{i}.invalid"), true)).ToArray();
        await using (var runtime = new DesktopRuntime(paths))
        {
            Tools(runtime);
            foreach (var device in servers) runtime.SaveConch(device, "private-" + device.Id);
            runtime.SaveConch(servers[0] with { Enabled = false });
            runtime.SaveConch(servers[0] with { Description = "changed" });
        }

        await using var reopened = new DesktopRuntime(paths);
        var catalog = await Success(reopened.BuildTools("c", Config, false), "shell_list", new { });
        var rows = catalog["devices"]!.AsArray();
        Assert.Equal(6, rows.Count);
        foreach (var server in reopened.ConchConfigurations)
        {
            Assert.Contains(rows, row => row!["name"]!.GetValue<string>() == server.Name);
            Assert.Equal("private-" + server.Id, reopened.ShellDevices.BeginEdit(reopened.ShellDevices.Read().Single(entry => entry.Id == server.Id)).ReadCredential());
        }
        Assert.DoesNotContain("private-device", catalog.ToJsonString());
        Assert.DoesNotContain("private-device", File.ReadAllText(paths.Settings));
        Assert.DoesNotContain("credentialRef", catalog.ToJsonString());
        foreach (string file in Directory.GetFiles(Path.Combine(paths.Root, "shell-credentials")))
            Assert.DoesNotContain("private-device", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public async Task MissingLegacyAndDamagedRecordsAreNotTargetsOrFakePasswords()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            Tools(runtime);
            foreach (string id in new[] { "legacy", "tampered", "replaced", "ok" })
                runtime.SaveConch(new(id, id, new Uri("https://example.invalid"), true), "private-" + id);
            runtime.Settings.Update(root =>
            {
                var rows = root["conchServers"]!.AsArray();
                rows[0]!.AsObject().Remove("credentialRef");
                var file = rows[1]!["credentialRef"]!.GetValue<string>() + ".dat";
                File.WriteAllBytes(Path.Combine(paths.Root, "shell-credentials", file), [1, 2, 3]);
                rows[2]!["endpoint"] = "https://different.invalid/";
            });
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Equal(4, reopened.ConchConfigurations.Count);
        foreach (var device in reopened.ConchConfigurations.Where(c => c.Id != "ok"))
        {
            Assert.False(reopened.HasConchSession(device.Id));
            Assert.Null(reopened.ShellDevices.BeginEdit(reopened.ShellDevices.Read().Single(entry => entry.Id == device.Id)).ReadCredential());
        }
        var list = await Success(Tools(reopened), "shell_list", new { });
        Assert.Equal(2, list["devices"]!.AsArray().Count);
        Assert.True(reopened.HasConchSession("ok"));
    }

    [Fact]
    public async Task SshPrivateKeyAndPassphraseStayBoundToTheOriginalConnection()
    {
        var paths = DesktopRuntimeTests.Paths();
        var server = new SshServerConfiguration("s", "Lab", "example.invalid", 22, "user", "SHA256:pin", true);
        string pem = "private-pem-" + new string('A', 9500);
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveSsh(server, privateKey: pem, passphrase: "private-phrase");
            runtime.SaveSsh(server with { Name = "New name" });
        }
        await using (var reopened = new DesktopRuntime(paths))
        {
            Assert.True(reopened.UsesSshPrivateKey("s"));
            Assert.DoesNotContain("private-", File.ReadAllText(paths.Settings));
            var row = reopened.Settings.Read().Element.GetProperty("sshServers")[0];
            var store = new ShellCredentialStore(reopened.Settings, paths.Root, reopened.LocalProtection);
            var original = store.Read(row, ShellCredentials.For(server));
            Assert.Equal(pem, original?.PrivateKey);
            Assert.Equal("private-phrase", original?.Passphrase);
            Assert.Null(reopened.ShellDevices.BeginEdit(reopened.ShellDevices.Read().Single()).ReadCredential());
            foreach (var changed in new[] { server with { Port = 23 }, server with { Host = "other.invalid" },
                server with { HostKey = "SHA256:other" }, server with { Username = "other" }, server with { Id = "other" } })
                Assert.Null(store.Read(row, ShellCredentials.For(changed)));
            var deletion = reopened.ShellDevices.PrepareDeletion(reopened.ShellDevices.Read().Single());
            Assert.True(await deletion.TryCommitAsync());
            Assert.Empty(Directory.GetFiles(Path.Combine(paths.Root, "shell-credentials")));
        }
        await using var final = new DesktopRuntime(paths);
        Assert.Empty(final.SshConfigurations);
    }

    [Fact]
    public async Task FailedReplacementKeepsPreviousSecretAndClearingRemovesIt()
    {
        var paths = DesktopRuntimeTests.Paths();
        var server = new ConchServerConfiguration("c", "Remote", new("https://remote.invalid/"), true);
        var directory = Path.Combine(paths.Root, "shell-credentials");
        await using (var runtime = new DesktopRuntime(paths))
        {
            runtime.SaveConch(server, "original");
            var file = Assert.Single(Directory.GetFiles(directory));
            var flags = File.GetAttributes(paths.Settings);
            File.SetAttributes(paths.Settings, flags | FileAttributes.ReadOnly);
            try { Assert.Throws<UnauthorizedAccessException>(() => runtime.SaveConch(server, "updated")); }
            finally { File.SetAttributes(paths.Settings, flags); }
            Assert.Equal(file, Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal("original", runtime.ShellDevices.BeginEdit(runtime.ShellDevices.Read().Single(entry => entry.Id == server.Id)).ReadCredential());
        }
        await using (var runtime = new DesktopRuntime(paths))
        {
            Assert.Equal("original", runtime.ShellDevices.BeginEdit(runtime.ShellDevices.Read().Single(entry => entry.Id == server.Id)).ReadCredential());
            runtime.SaveConch(server, "updated");
            Assert.Single(Directory.GetFiles(directory));
            runtime.SaveConch(server with { Enabled = false }, "");
            Assert.Empty(Directory.GetFiles(directory));
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.False(reopened.HasConchSession(server.Id));
    }
}
