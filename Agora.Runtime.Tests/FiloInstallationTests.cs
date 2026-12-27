using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class FiloInstallationTests
{
    [Fact]
    public async Task ARunningDesktopPicksUpInstallationAndInvalidatesEstablishedConnectionsOnRemoval()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(14));
        var token = timeout.Token;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var path = Path.Combine(runtime.Paths.Root, "filo-remote.key");
        await using var watch = FiloRemoteServer.Watch(runtime);
        Assert.NotNull(watch);
        var key = RandomNumberGenerator.GetBytes(32);
        await SaveKeyAsync(path, key, token);
        await using var stale = await ConnectAsync(key, token);
        File.Delete(path);
        await Assert.ThrowsAnyAsync<IOException>(() => PingAsync(stale, token));
        var replacement = RandomNumberGenerator.GetBytes(32);
        await SaveKeyAsync(path, replacement, token);
        await using var active = await ConnectAsync(replacement, token);
        await PingAsync(active, token);
        await using var rotated = await ConnectAsync(replacement, token);
        await SaveKeyAsync(path, key, token);
        await Assert.ThrowsAnyAsync<IOException>(() => PingAsync(rotated, token));
        await using var restored = await ConnectAsync(key, token);
        await PingAsync(restored, token);
    }

    private static async Task SaveKeyAsync(string path, byte[] key, CancellationToken token)
    {
        await File.WriteAllBytesAsync(path + ".new", key, token);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path + ".new", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(path + ".new", path, true);
    }

    [Fact]
    public async Task LinuxBridgeRefusesPublicLinkedOrMalformedCredentials()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var path = Path.Combine(runtime.Paths.Root, "filo-remote.key");
        await SaveKeyAsync(path, RandomNumberGenerator.GetBytes(32), TestContext.Current.CancellationToken);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        Assert.Null(FiloRemoteServer.TryStart(runtime));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(path, path + ".second");
        File.CreateSymbolicLink(path, path + ".second");
        Assert.Null(FiloRemoteServer.TryStart(runtime));
        File.Delete(path);
        await SaveKeyAsync(path, new byte[33], TestContext.Current.CancellationToken);
        Assert.Null(FiloRemoteServer.TryStart(runtime));
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(byte[] key, CancellationToken token)
    {
        var pipe = ExecutionPlatform.Current.FiloEndpoint("agora-filo-" + Convert.ToHexStringLower(SHA256.HashData(key)));
        var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await stream.ConnectAsync(token);
            var nonce = new byte[32];
            await stream.ReadExactlyAsync(nonce, token);
            await stream.WriteAsync(HMACSHA256.HashData(key, (byte[])[1, .. nonce]), token);
            var proof = new byte[32];
            await stream.ReadExactlyAsync(proof, token);
            Assert.Equal(HMACSHA256.HashData(key, (byte[])[2, .. nonce]), proof);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static async Task PingAsync(Stream stream, CancellationToken token)
    {
        var command = JsonSerializer.SerializeToUtf8Bytes(new { op = "info" });
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, command.Length);
        await stream.WriteAsync(size, token);
        await stream.WriteAsync(command, token);
        await stream.ReadExactlyAsync(size, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        Assert.InRange(length, 1, 4096);
        var result = new byte[length];
        await stream.ReadExactlyAsync(result, token);
        Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(result).GetProperty("version").GetInt32());
    }
}
