using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ShellDeviceCatalogTests
{
    private static readonly ConchServerConfiguration Conch = new("same", "Lab", new("https://example.invalid/"));
    private static readonly SshServerConfiguration Ssh = new("same", "Lab", "example.invalid", 22, "user", "SHA256:fixture");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameDefinitionWithNewCredentialRejectsEveryOldEntryIncludingProtocolChanges(bool ssh)
    {
        var paths = DesktopRuntimeTests.Paths();
        ShellDeviceEntry stale;
        ShellDeviceEdit retired;
        await using (var runtime = new DesktopRuntime(paths))
        {
            var devices = runtime.ShellDevices;
            void Save(string value)
            {
                if (ssh) runtime.SaveSsh(Ssh, value);
                else runtime.SaveConch(Conch, value);
            }
            Save("first");
            var original = Assert.Single(devices.Read());
            var edit = devices.BeginEdit(original);
            Assert.Equal("first", edit.ReadCredential());
            Save("second");
            Assert.Throws<InvalidOperationException>(() => devices.BeginEdit(original));
            Assert.Throws<InvalidOperationException>(() => edit.ReadCredential());
            Assert.Throws<InvalidOperationException>(() => devices.SetEnabled(original, true));
            Assert.Throws<InvalidOperationException>(() => edit.SaveConch(Conch, "stale"));
            Assert.Throws<InvalidOperationException>(() => edit.SaveSsh(Ssh, "stale", null, null));
            Assert.False(await devices.PrepareDeletion(original).TryCommitAsync());
            stale = Assert.Single(devices.Read());
            Assert.Equal("second", devices.BeginEdit(stale).ReadCredential());
            Assert.Equal("second", devices.BeginEdit(devices.SetEnabled(stale, true)).ReadCredential());
            stale = Assert.Single(devices.Read());
            retired = devices.BeginEdit(stale);
        }
        await using var reopened = new DesktopRuntime(paths);
        Assert.Throws<InvalidOperationException>(() => retired.ReadCredential());
        Assert.Throws<InvalidOperationException>(() => retired.SaveConch(Conch, "stale"));
        Assert.Throws<InvalidOperationException>(() => reopened.ShellDevices.BeginEdit(stale));
        var current = reopened.ShellDevices.BeginEdit(Assert.Single(reopened.ShellDevices.Read()));
        Assert.Equal("second", current.ReadCredential());
        if (ssh) current.SaveConch(Conch, "new");
        else current.SaveSsh(Ssh, "new", null, null);
        Assert.Throws<InvalidOperationException>(() => current.ReadCredential());
        Assert.Equal("new", reopened.ShellDevices.BeginEdit(Assert.Single(reopened.ShellDevices.Read())).ReadCredential());
    }

    [Fact]
    public async Task StorageConflictIsDetectedDuringPublicationAndRetiresOnlyTheStagedFile()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.SaveConch(Conch, "first");
        var directory = Path.Combine(paths.Root, "shell-credentials");
        var initial = Assert.Single(Directory.GetFiles(directory));
        var edit = runtime.ShellDevices.BeginEdit(Assert.Single(runtime.ShellDevices.Read()));
        runtime.Settings.Update(root => root["conchServers"]![0]!["credentialRef"] = Guid.NewGuid().ToString("N"));
        var before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => edit.ReadCredential());
        Assert.Throws<InvalidOperationException>(() => edit.SaveConch(Conch, "staged"));
        Assert.Equal(initial, Assert.Single(Directory.GetFiles(directory)));
        Assert.Equal(before, runtime.Settings.Read().Json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenamingALockedDeviceKeepsItsRecordExtensionsAndOtherEdits(bool ssh)
    {
        var paths = DesktopRuntimeTests.Paths();
        string key = ssh ? "sshServers" : "conchServers";
        await using (var runtime = new DesktopRuntime(paths))
        {
            if (ssh) runtime.SaveSsh(Ssh, "first");
            else runtime.SaveConch(Conch, "first");
        }
        var file = Assert.Single(Directory.GetFiles(Path.Combine(paths.Root, "shell-credentials")));
        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, [1, 2, 3]);
        await using (var runtime = new DesktopRuntime(paths))
        {
            var devices = runtime.ShellDevices;
            var row = Assert.Single(devices.Read());
            Assert.False(row.Configured);
            var edit = devices.BeginEdit(row);
            Assert.Null(edit.ReadCredential());
            runtime.Settings.Update(root => root[key]![0]!["extension"] = new JsonObject { ["other"] = 7 });
            runtime.SaveConch(Conch with { Id = "independent", Name = "Other" }, "other");
            if (ssh) edit.SaveSsh(Ssh with { Name = "Changed" }, null, null, null);
            else edit.SaveConch(Conch with { Name = "Changed" }, null);
            Assert.Equal(2, devices.Read().Count);
            var saved = runtime.Settings.Read().Element.GetProperty(key).EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == row.Id);
            Assert.Equal(7, saved.GetProperty("extension").GetProperty("other").GetInt32());
            Assert.Equal(Path.GetFileNameWithoutExtension(file), saved.GetProperty("credentialRef").GetString());
            Assert.True(File.Exists(file));
        }
        File.WriteAllBytes(file, bytes);
        await using var reopened = new DesktopRuntime(paths);
        var changed = reopened.ShellDevices.Read().Single(item => item.Name == "Changed");
        Assert.Equal("first", reopened.ShellDevices.BeginEdit(changed).ReadCredential());
    }

    [Fact]
    public async Task AStaleClickCannotTurnAConcurrentRevocationIntoAPermissionGrant()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var field = runtime.ShellDevices.Tools;
        var visible = field.Read();
        Assert.True(visible.Enabled);
        runtime.Settings.Update(root => root["shellEnabled"] = false);
        Assert.False(field.TryChange(visible));
        Assert.False(runtime.ShellEnabled);
    }
}
