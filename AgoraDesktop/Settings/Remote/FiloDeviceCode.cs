using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Agora.Execution.FiloManagement;

namespace AgoraDesktop;

internal static class FiloDeviceCode
{
    // A specific listener takes priority over interface discovery. Never advertise a
    // different interface for localhost, and never hand a phone an unspecified address.
    internal static IPAddress[] Addresses(FiloPairing pairing, IEnumerable<string> local)
    {
        var bind = IPAddress.Parse(pairing.Address);
        if (bind.IsIPv4MappedToIPv6) bind = bind.MapToIPv4();
        bool anyV4 = bind.Equals(IPAddress.Any);
        if (!anyV4 && !bind.Equals(IPAddress.IPv6Any)) return Usable(bind) ? [bind] : [];
        return local.Select(value => IPAddress.TryParse(value, out var ip) ? ip : null)
            .OfType<IPAddress>().Where(ip => !anyV4 || ip.AddressFamily == AddressFamily.InterNetwork)
            .Where(Usable).Distinct().OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
    }

    private static bool Usable(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is > 0 and < 224 && !(b[0] == 169 && b[1] == 254);
        }
        return !ip.Equals(IPAddress.IPv6Any) && !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast &&
            !ip.IsIPv4MappedToIPv6 && ip.ScopeId == 0;
    }

    // This code has the same authority as the existing manual token. It is neither
    // a Device Sync invitation nor a URL, and must never reach logging or the clipboard.
    internal static string EncodeTailcat(FiloPairing pairing, string computer, long expiry)
    {
        if (pairing.Tunnel == null) throw new InvalidOperationException();
        string label = computer.Length <= 64 && computer.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            ? computer : "";
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(label)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (name.Length + pairing.Tunnel.Length > 406) name = "";
        return FormattableString.Invariant($"agora-filo-v2.{pairing.Tunnel}.{pairing.Token}.{expiry}.{name}");
    }

    internal static string Encode(FiloPairing pairing, IPAddress address, string computer)
    {
        if (!Usable(address)) throw new ArgumentException(nameof(address));
        string label = computer.Length <= 64 && computer.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            ? computer : "";
        static string Field(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return FormattableString.Invariant($"agora-filo-v1.{Field(address.GetAddressBytes())}.{pairing.Port}.{pairing.Token}.{Field(Encoding.UTF8.GetBytes(label))}");
    }
}
