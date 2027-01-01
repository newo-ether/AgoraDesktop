using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

// Desktop receives first. Keep a peer header only when its verified manifest also
// matches the native projection acknowledged in this authenticated session.
internal sealed class ReopenProof(SyncProofStore store, string pair)
{
    private readonly Dictionary<string, (string Digest, string Headers)> received = new();

    private string Checksum(string key, string value) =>
        Hex(Hash(System.Text.Encoding.UTF8.GetBytes($"v1/{pair}/{key}/{value}")));

    internal string? Read(string key)
    {
        var value = store.Read(pair, key);
        if (value is not { Length: 320 } || !value.All(char.IsAsciiHexDigitLower)) return null;
        return value[256..] == Checksum(key, value[..256]) ? value[..256] : null;
    }

    internal string? Arm(string key) => received.ContainsKey(key) ? store.Arm(pair, key) : null;

    internal void Received(string key, byte[] body, byte[] scope, byte[] edit) =>
        received[key] = (Hex(Hash(body)), Hex(scope) + Hex(edit));

    internal void Acknowledged(string key, string fence, byte[] body, byte[] scope, byte[] edit)
    {
        if (!received.Remove(key, out var peer) || peer.Digest != Hex(Hash(body))) return;
        string value = Hex(scope) + Hex(edit) + peer.Headers;
        store.Seal(pair, key, fence, value + Checksum(key, value));
    }
}
