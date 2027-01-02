using System.Net;
using System.Security.Cryptography;

namespace Agora.Execution.FiloManagement;

public enum FiloState { NotInstalled, Running, Stopped, Busy, Unrecognized, Unsupported }

public sealed record FiloStatus(FiloState State, string Revision, IReadOnlyList<string> Clients, bool Modified = false, bool Managed = true)
{
    public bool Installed => State is FiloState.Running or FiloState.Stopped or FiloState.Busy;
    public string ShortRevision => Revision.Length > 8 ? Revision[..8] : Revision;
}

internal static class FiloClients
{
    internal static readonly string[] Order =
    [
        "agora-desktop", "codex-desktop", "codex-cli", "claude-code", "claude-desktop",
        "opencode", "opencode-desktop", "deepseek-harness", "deepseek-service", "antigravity-cli", "antigravity-desktop"
    ];

    internal static string[] Canonical(IEnumerable<string> input)
    {
        var ids = input.Select(x => x switch
        {
            "deepseek-desktop" => "deepseek-harness",
            "opencode-admin" => "opencode",
            _ => x
        }).ToHashSet(StringComparer.Ordinal);
        if (ids.Except(Order).Any()) throw new InvalidDataException("Unrecognized Filo integration.");
        return Order.Where(ids.Contains).ToArray();
    }
}


public enum FiloAction { Install, Configure, Upgrade, Start, Stop, Restart, Uninstall }

public sealed class FiloPairing
{
    internal FiloPairing(string address, int port, string token, string? tunnel = null, string? mode = null)
    {
        if (!IPAddress.TryParse(address, out _) || port is < 1 or > 65535 ||
            token.Length != 64 || !token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        if (!string.IsNullOrEmpty(tunnel) && !Tailcat.Valid(tunnel)) throw new InvalidDataException();
        Tunnel = string.IsNullOrEmpty(tunnel) ? null : tunnel;
        Transport = mode;
        Address = address;
        Port = port;
        Token = token;
    }

    public string Address { get; }
    public int Port { get; }
    public string Token { get; }
    public string? Tunnel { get; }
    public string? Transport { get; }
    public override string ToString() => "Filo pairing";
}

internal sealed record FiloPayload(byte[] Content, string Revision, IReadOnlySet<string> Ancestors)
{
    internal string Digest { get; } = Convert.ToHexString(SHA256.HashData(Content));
    public override string ToString() => Revision;
}

public sealed class FiloPlan
{
    internal FiloPlan(FiloAction action, FiloStatus before, FiloPayload? payload, string[] available)
        => (Action, Before, Payload, Available) = (action, before, payload, Array.AsReadOnly(available));

    public FiloAction Action { get; }
    public FiloStatus Before { get; }
    public IReadOnlyList<string> Available { get; }
    public string Target => Payload?.Revision ?? Before.Revision;
    internal FiloPayload? Payload { get; }
}

internal abstract class FiloDriver
{
    internal abstract Task<FiloStatus> InspectAsync(CancellationToken cancel);
    internal abstract Task<FiloPayload> InstalledAsync(string revision, CancellationToken cancel);
    internal abstract Task<FiloPayload> DownloadAsync(FiloReleases releases, FiloRelease release, CancellationToken cancel);
    internal abstract Task<string[]> DiscoverAsync(FiloPayload payload, CancellationToken cancel);
    internal abstract Task ApplyAsync(FiloPlan plan, string[] selection);
    internal abstract Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel);
    protected static byte[]? Embedded(string name)
    {
        using var input = typeof(FiloDriver).Assembly.GetManifestResourceStream(name);
        return input == null ? null : FiloPackage.ReadBounded(input, FiloPackage.MaxArchive);
    }
}

public interface IFiloManager
{
    Task<FiloStatus> StatusAsync(CancellationToken cancel);
    Task<FiloPlan?> PrepareAsync(FiloStatus expected, FiloAction action, CancellationToken cancel);
    Task<FiloStatus> ApplyAsync(FiloPlan plan, IReadOnlyList<string> clients);
    Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel);
}

public sealed class FiloManager : IFiloManager
{
    private readonly FiloDriver driver;
    private readonly Func<HttpClient> transport;
    private readonly SemaphoreSlim mutation = new(1, 1);
    private sealed record ReleaseLimit(HttpStatusCode Status, DateTimeOffset RetryAt);
    private volatile ReleaseLimit? releaseLimit;
    private volatile ReleaseLimit? installLimit;
    private readonly FiloRelease installRelease;

    public FiloManager(DesktopRuntime runtime)
        : this(ExecutionPlatform.Current.FiloDriver, () => runtime.CreateNetworkClient(publicOnly: true)) { }

    internal FiloManager(FiloDriver driver, Func<HttpClient> transport, FiloRelease? installRelease = null) =>
        (this.driver, this.transport, this.installRelease) = (driver, transport, installRelease ?? FiloRelease.Install);

    public Task<FiloStatus> StatusAsync(CancellationToken cancel) =>
        Task.Run(() => driver.InspectAsync(cancel), cancel);

    private async Task<FiloStatus> CheckAsync(FiloStatus expected, CancellationToken cancel)
    {
        var live = await StatusAsync(cancel).ConfigureAwait(false);
        if (live.State != expected.State || live.Revision != expected.Revision || live.Modified != expected.Modified ||
            live.Managed != expected.Managed || !live.Clients.SequenceEqual(expected.Clients) ||
            live.State is not (FiloState.NotInstalled or FiloState.Stopped or FiloState.Running))
            throw new InvalidOperationException("Filo changed. Refresh and try again.");
        return live with { Clients = Array.AsReadOnly(FiloClients.Canonical(live.Clients)) };
    }

    public async Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel)
    {
        var current = await CheckAsync(expected, cancel).ConfigureAwait(false);
        if (current.State != FiloState.Running) throw new InvalidOperationException();
        return await driver.PairAsync(current, cancel).ConfigureAwait(false);
    }

    // Only the explicit Install and Upgrade actions resolve public releases.
    private async Task<FiloPayload?> CandidateAsync(FiloStatus current, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if ((current.Installed ? releaseLimit : installLimit) is { } limit && limit.RetryAt > DateTimeOffset.UtcNow)
            throw new FiloRateLimitException(limit.Status, limit.RetryAt);
        try
        {
            return await PublishedAsync(current, cancel).ConfigureAwait(false);
        }
        catch (FiloRateLimitException error)
        {
            var blocked = new ReleaseLimit(error.StatusCode!.Value, error.RetryAt);
            if (current.Installed) releaseLimit = blocked;
            else installLimit = blocked;
            throw;
        }
    }

    private async Task<FiloPayload?> PublishedAsync(FiloStatus current, CancellationToken cancel)
    {
        using var client = transport();
        var releases = new FiloReleases(client);
        var release = current.Installed ? await releases.LatestAsync(cancel).ConfigureAwait(false) : installRelease;
        if (current.Installed && release.Revision == current.Revision) return null;
        var candidate = await driver.DownloadAsync(releases, release, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (candidate.Revision != release.Revision) throw new InvalidDataException();
        if (current.Installed && !candidate.Ancestors.Contains(current.Revision)) return null;
        return candidate;
    }

    public async Task<FiloPlan?> PrepareAsync(FiloStatus expected, FiloAction action, CancellationToken cancel)
    {
        var current = await CheckAsync(expected, cancel).ConfigureAwait(false);
        if (!Enum.IsDefined(action) || (action == FiloAction.Install) == current.Installed ||
            action == FiloAction.Start && current.State != FiloState.Stopped ||
            action is FiloAction.Restart or FiloAction.Stop && current.State != FiloState.Running)
            throw new InvalidOperationException();
        FiloPayload? payload = null;
        if (action is FiloAction.Install or FiloAction.Upgrade)
        {
            if (current.Modified) throw new InvalidOperationException();
            payload = await CandidateAsync(current, cancel).ConfigureAwait(false);
            if (payload == null) return null;
        }
        else if (action is FiloAction.Configure or FiloAction.Uninstall)
        {
            if (!current.Managed) throw new InvalidOperationException();
            payload = await driver.InstalledAsync(current.Revision, cancel).ConfigureAwait(false);
            if (payload.Revision != current.Revision) throw new InvalidDataException();
        }
        var available = action is FiloAction.Install or FiloAction.Configure
            ? FiloClients.Canonical((await driver.DiscoverAsync(payload!, cancel).ConfigureAwait(false)).Concat(current.Clients))
            : [];
        return new FiloPlan(action, current, payload, available);
    }

    // After consent the installer owns the transaction. Closing Settings must not interrupt it.
    public async Task<FiloStatus> ApplyAsync(FiloPlan plan, IReadOnlyList<string> clients)
    {
        if (!await mutation.WaitAsync(0).ConfigureAwait(false)) throw new InvalidOperationException();
        try
        {
            var before = await CheckAsync(plan.Before, CancellationToken.None).ConfigureAwait(false);
            string[] selected = FiloClients.Canonical(clients);
            if (plan.Action is FiloAction.Install or FiloAction.Configure)
            {
                if (selected.Length == 0 || selected.Except(plan.Available).Any()) throw new InvalidOperationException();
            }
            else if (!before.Clients.SequenceEqual(selected)) throw new InvalidOperationException();

            await driver.ApplyAsync(plan, selected).ConfigureAwait(false);
            var after = await StatusAsync(CancellationToken.None).ConfigureAwait(false);
            var expected = plan.Action switch
            {
                FiloAction.Uninstall => FiloState.NotInstalled,
                FiloAction.Stop => FiloState.Stopped,
                _ => FiloState.Running,
            };
            if (after.State != expected || after.Installed &&
                (after.Revision != plan.Target || !after.Clients.SequenceEqual(selected)))
                throw new InvalidDataException("Filo verification failed.");
            return after;
        }
        finally { mutation.Release(); }
    }
}
