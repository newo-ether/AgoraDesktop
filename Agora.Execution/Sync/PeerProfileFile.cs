using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution.Sync;

// An interrupted receipt must never turn a pending bind into a startup listener.
internal sealed record PreviousRoute(string Address, string? Target, string? Tunnel)
{
    public override string ToString() => "PreviousRoute";
}

internal static class PeerProfileFile
{
    internal static PeerProfile Load(string path, IRecordProtection protection)
    {
        var data = protection.Unprotect("peer/device.v1", File.ReadAllBytes(path));
        try
        {
            var restored = JsonSerializer.Deserialize<PeerProfile>(data);
            if (restored?.Roster == null || restored.PhoneKeys == null) throw new InvalidDataException();
            return Recover(restored);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static PeerProfile Recover(PeerProfile value) => value.Rollback is not { } prior ? value :
        value with { Address = prior.Address, Target = prior.Target, Tunnel = prior.Tunnel, Rollback = null };

    internal static void Save(string path, IRecordProtection protection, PeerProfile value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            byte[] encrypted = protection.Protect("peer/device.v1", data, !File.Exists(path));
            using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(true);
            }
            File.Move(path + ".new", path, true);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
