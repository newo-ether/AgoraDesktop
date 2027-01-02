using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

internal sealed record PeerTarget(string Host, int Port)
{
    public static bool ValidBinding(string bind, string target)
    {
        try
        {
            if (bind == "Tailcat") return target == "";
            var local = PeerTarget.Parse(bind, local: true);
            var remote = PeerTarget.Parse(target == "" ? bind : target);
            return !IPAddress.IsLoopback(IPAddress.Parse(local.Host)) &&
                (!IPAddress.TryParse(remote.Host, out var ip) || !IPAddress.IsLoopback(ip));
        }
        catch (InvalidDataException) { return false; }
    }

    internal const int Default = 39453;
    internal string Text => (Host.Contains(':') ? $"[{Host}]" : Host) + (Port == Default ? "" : $":{Port}");
    public override string ToString() => "PeerTarget";

    internal static PeerTarget Parse(string value, bool local = false)
    {
        Check(value.Length is > 0 and <= 261 && !value.StartsWith("tc", StringComparison.OrdinalIgnoreCase));
        bool bracket = value[0] == '[';
        int end = bracket ? value.IndexOf(']') : value.IndexOf(':');
        Check(!bracket || end > 1);
        string host = end < 0 ? value : bracket ? value[1..end] : value[..end];
        string tail = end < 0 ? "" : value[(bracket ? end + 1 : end)..];
        int port = Default;
        if (tail.Length != 0)
            Check(tail.StartsWith(':') && int.TryParse(tail.AsSpan(1), out port) && port is >= 1 and <= 65535 && tail == ":" + port);
        if (IPAddress.TryParse(host, out var ip))
        {
            Check(!ip.IsIPv4MappedToIPv6 && !host.Contains('%') && bracket == (ip.AddressFamily == AddressFamily.InterNetworkV6));
            Check(bracket ? !ip.IsIPv6LinkLocal && !ip.IsIPv6Multicast && !ip.Equals(IPAddress.IPv6Any)
                : ip.ToString() == host && ip.GetAddressBytes()[0] is > 0 and < 224 && !host.StartsWith("169.254.", StringComparison.Ordinal));
            return new(ip.ToString(), port);
        }
        Check(!local && !bracket && host.Length <= 253 && host.Contains('.') &&
            host.Split('.').All(s => s.Length is > 0 and <= 63 && s[0] != '-' && s[^1] != '-' &&
                s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) && char.IsAsciiLetter(host.Split('.')[^1][0]));
        return new(host.ToLowerInvariant(), port);
    }
}

// The offer is short lived, independent of pairing and bound to the existing roster.
internal sealed class PeerRoute(string bind, string target, string? tunnel)
{
    internal readonly byte[] Nonce = PeerIdentity.Random();
    internal readonly long Expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;
    internal readonly string Bind = bind;
    internal readonly string Target = target;
    internal readonly string? Tunnel = tunnel;
    internal string Code(PeerIdentity id) => PeerIdentity.Token("agora-route-v1.",
        Pack(id.Record("route/1", id.RosterId, Nonce, Expiry, Target)));

    internal static readonly SslApplicationProtocol Protocol = new("agora-route/1");
    internal static async Task<PeerRoute?> Prove(SslStream tls, PeerIdentity id, PeerRoute? offer, bool candidate, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(12000);
        var ct = deadline.Token;
        var request = ArrayOf(id.Verified(await Read(tls, ct)), 4);
        byte[] challenge = Bytes(request[2]);
        bool manual = request[3] == null;
        Check(!manual || !candidate);
        if (!manual) Check(offer != null && candidate == (offer.Bind != id.Profile.Address) && offer.Expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Expect(request, new object?[] { "probe/1", id.RosterId, challenge, manual ? null : offer!.Nonce });
        byte[] response = PeerIdentity.Random();
        await Write(tls, id.Record("ready/1", id.RosterId, challenge, response), ct);
        Expect(id.Verified(await Read(tls, ct)), new object[] { "accept/1", id.RosterId, challenge, response });
        return manual ? null : offer;
    }
}

// Only the route verification protocol is accepted by a temporary endpoint.
internal sealed class PeerRouteWindow
{
    internal PeerTunnel? Bridge { get; set; }
    private readonly PeerListener worker = new();
    private volatile PeerRoute? pending;
    internal bool Committing { get; private set; }
    internal PeerProfile Begin(PeerRoute change, PeerProfile profile)
    {
        Check(!Committing && Current(change) && profile.Enabled);
        Committing = true;
        return profile with
        {
            Address = change.Bind, Target = change.Bind == "Tailcat" ? null : change.Target, Tunnel = change.Tunnel,
            Rollback = new(profile.Address, profile.Target, profile.Tunnel)
        };
    }

    internal void Finish() { Committing = false; Stop(); }
    internal Task Pending => worker.Pending;
    internal void Stop()
    {
        pending = null;
        worker.Stop();
    }

    internal void Start(PeerProfile active, string bind, string target, string? currentTunnel, object gate,
        Action<string?> publish, Action refresh, Func<PeerRoute, Func<Task>, Task> commit)
    {
        Check(!Committing && !worker.Running && (bind != "Tailcat" || target.Length == 0));
        string local = bind == "Tailcat" ? bind : PeerTarget.Parse(bind, true).Text;
        string remote = local == "Tailcat" ? "" : PeerTarget.Parse(target == "" ? local : target).Text;
        worker.Start(token => Run(active, local, token,
            (endpoint, id, ct) =>
            {
                lock (gate)
                {
                    ct.ThrowIfCancellationRequested();
                    pending = new(local, local == "Tailcat" ? endpoint?.Address ?? currentTunnel ?? throw new InvalidDataException() : remote,
                        endpoint?.Profile ?? active.Tunnel);
                    publish(pending.Code(id));
                }
                refresh();
            }, (tls, id, separate, ct) => Confirm(tls, id, separate, ct, commit), ended =>
            {
                lock (gate)
                {
                    if (ended.IsCancellationRequested || Committing) return;
                    Stop();
                    publish(null);
                }
                refresh();
            }));
    }

    internal async Task Confirm(SslStream tls, PeerIdentity id, bool separate, CancellationToken ct, Func<PeerRoute, Func<Task>, Task> commit)
    {
        var change = await PeerRoute.Prove(tls, id, pending, separate, ct);
        var reply = id.Record("saved/1", id.RosterId, change?.Nonce);
        if (change == null) { await Write(tls, reply, ct); return; }
        await commit(change, async () =>
        {
            ct.ThrowIfCancellationRequested();
            Check(change == pending && change.Expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            using var send = new CancellationTokenSource(2000);
            await Write(tls, reply, send.Token);
        });
    }
    internal bool Current(PeerRoute change) => change == pending && change.Expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task Run(PeerProfile active, string local, CancellationToken token,
        Action<PeerEndpoint?, PeerIdentity, CancellationToken> show,
        Func<SslStream, PeerIdentity, bool, CancellationToken, Task> confirm, Action<CancellationToken> ended)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(120000);
        var ct = timeout.Token;
        try
        {
            using var endpoint = local == active.Address ? null : await PeerEndpoint.Open(local, active.Tunnel, ct, Bridge);
            using var id = new PeerIdentity(active);
            show(endpoint, id, ct);
            if (endpoint == null) await Task.Delay(Timeout.Infinite, ct);
            while (endpoint != null && !ct.IsCancellationRequested)
            {
                using var client = await endpoint.AcceptTcpClientAsync(ct);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(20000);
                try
                {
                    using var tls = await PeerProtocol.Authenticate(client.GetStream(), id, false, attempt.Token, routeOnly: true);
                    await confirm(tls, id, true, attempt.Token);
                    return;
                }
                catch (Exception) when (!ct.IsCancellationRequested) { await Task.Delay(150, ct); }
            }
        }
        catch (Exception) { ended(token); return; }
        ended(token);
    }
}
