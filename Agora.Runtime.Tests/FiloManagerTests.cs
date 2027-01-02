using System.Net;
using Xunit;
using Agora.Execution.FiloManagement;

namespace Agora.Runtime.Tests;

public sealed class FiloManagerTests
{
    private static readonly string Current = new('b', 40);
    private static readonly string Previous = new('a', 40);
    private static readonly string[] Apps = ["agora-desktop", "codex-cli"];
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static HttpClient ReleaseClient(string revision, Func<string, HttpResponseMessage> asset,
        Action<string>? requested = null) => new(new Client(request =>
    {
        string path = request.RequestUri!.AbsolutePath;
        requested?.Invoke(path);
        const string prefix = "/newo-ether/filo/releases/download/v1.2.3/";
        return path switch
        {
            "/repos/newo-ether/filo/releases/latest" => new(HttpStatusCode.OK)
                { Content = new StringContent("""{"tag_name":"v1.2.3","draft":false,"prerelease":false}""") },
            "/repos/newo-ether/filo/commits/v1.2.3" => new(HttpStatusCode.OK) { Content = new StringContent(revision) },
            _ when path.StartsWith(prefix, StringComparison.Ordinal) => asset(path[prefix.Length..]),
            _ => throw new InvalidOperationException("Unexpected request")
        };
    }));

    private static FiloRelease Pin(byte[] archive, string? revision = null) => new("v1.2.3", revision ?? Current,
        new Dictionary<string, string> { ["filo-windows-amd64.zip"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive)) });

    private static HttpClient WindowsRelease(byte[] archive, Action<string>? requested = null,
        bool corrupt = false) => ReleaseClient(Current, name =>
    {
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive));
        return name switch
        {
            "checksums.txt" => new(HttpStatusCode.OK) { Content = new StringContent($"{digest}  filo-windows-amd64.zip\n") },
            "filo-windows-amd64.zip" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? [0] : archive) },
            _ => throw new InvalidOperationException("Unexpected asset")
        };
    }, requested);

    private sealed class FakeDriver : FiloDriver
    {
        public FiloStatus Live = new(FiloState.NotInstalled, "", []);
        public int Writes;
        public bool Ignore;
        public TaskCompletionSource? Gate;
        internal override Task<FiloStatus> InspectAsync(CancellationToken cancel) => Task.FromResult(Live);
        public int Discoveries;
        internal override async Task<FiloPayload> DownloadAsync(FiloReleases releases, FiloRelease release, CancellationToken cancel)
        {
            var data = await releases.AssetAsync(release, "checksums.txt", "filo-windows-amd64.zip", cancel);
            var identity = WindowsFiloArchive.Verify(data).Identity;
            return new(data, identity.Revision, identity.Ancestors);
        }
        internal override Task<string[]> DiscoverAsync(FiloPayload payload, CancellationToken cancel)
        {
            Discoveries++;
            return Task.FromResult(Apps);
        }
        internal override Task<FiloPairing> PairAsync(FiloStatus expected, CancellationToken cancel) =>
            Task.FromResult(new FiloPairing("127.0.0.1", 7435, new('a', 64)));
        internal override Task<FiloPayload> InstalledAsync(string revision, CancellationToken cancel) =>
            Task.FromResult(new FiloPayload([], revision, new HashSet<string>()));
        internal override async Task ApplyAsync(FiloPlan plan, string[] selection)
        {
            Writes++;
            if (Gate != null) await Gate.Task;
            if (!Ignore)
                Live = new(plan.Action switch
                {
                    FiloAction.Stop => FiloState.Stopped,
                    FiloAction.Uninstall => FiloState.NotInstalled,
                    _ => FiloState.Running
                }, plan.Target, selection);
        }
    }

    private static byte[] WindowsArchive(bool corrupt = false)
    {
        string[] paths = ["Install-Filo.ps1", "scripts/install.ps1", "scripts/windows/Uninstall-Transaction.ps1",
            "tools/filo.exe", "tools/filo-codex-shim.exe", "tools/nssm.exe", "tools/FiloBackground.exe"];
        byte[] fixture = [1, 2, 3];
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fixture));
        var manifest = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            revision = Current, managementVersion = 1, ancestors = new[] { Previous },
            files = paths.Select(path => new { path, sha256 = digest })
        });
        using var data = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(data, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            foreach (var path in paths.Append("manifest.json"))
            {
                var item = archive.CreateEntry($"filo-windows-{Current}/{path}");
                using var output = item.Open();
                output.Write(path == "manifest.json" ? manifest : corrupt ? new byte[] { 0 } : fixture);
            }
        }
        return data.ToArray();
    }

    [Fact]
    public async Task InstallerIsAbsentAndOnlyVerifiedDownloadsReachDiscovery()
    {
        var names = typeof(FiloManager).Assembly.GetManifestResourceNames();
        Assert.DoesNotContain("FiloWindows.zip", names);
        Assert.DoesNotContain("FiloWindows.zip.br", names);
        Assert.DoesNotContain("FiloLinux", names);
        var driver = new FakeDriver();
        var archive = WindowsArchive();
        int attempt = 0;
        var manager = new FiloManager(driver, () => ++attempt switch
        {
            1 => new HttpClient(new Client(_ => throw new HttpRequestException("offline"))),
            2 => WindowsRelease(archive, corrupt: true),
            _ => WindowsRelease(archive)
        }, Pin(archive));
        var status = await manager.StatusAsync(Token);
        Assert.Equal(0, attempt);
        await Assert.ThrowsAsync<HttpRequestException>(() => manager.PrepareAsync(status, FiloAction.Install, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.PrepareAsync(status, FiloAction.Install, Token));
        var broken = WindowsArchive(corrupt: true);
        var invalidFile = new FiloManager(driver, () => WindowsRelease(broken), Pin(broken));
        var wrongRevision = new FiloManager(driver, () => WindowsRelease(archive), Pin(archive, Previous));
        await Assert.ThrowsAsync<InvalidDataException>(() => invalidFile.PrepareAsync(status, FiloAction.Install, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => wrongRevision.PrepareAsync(status, FiloAction.Install, Token));
        Assert.Equal(0, driver.Discoveries);
        Assert.Equal(status, await manager.StatusAsync(Token));
        Assert.Equal(Current, (await manager.PrepareAsync(status, FiloAction.Install, Token))?.Target);
        Assert.Equal(1, driver.Discoveries);
        Assert.Equal(0, driver.Writes);
    }

    [Fact]
    public async Task CancellationDoesNotInstallAndMatchingOrUnrelatedVersionsCannotUpgrade()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var driver = new FakeDriver();
        var requests = new List<string>();
        var archive = WindowsArchive();
        var manager = new FiloManager(driver, () => WindowsRelease(archive, path =>
        {
            requests.Add(path);
            if (path.EndsWith(".zip", StringComparison.Ordinal)) stop.Cancel();
        }), Pin(archive));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.PrepareAsync(driver.Live, FiloAction.Install, stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(0, driver.Discoveries);
        requests.Clear();
        driver.Live = new(FiloState.Running, Current, Apps);
        Assert.Null(await manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token));
        Assert.Equal(2, requests.Count);
        driver.Live = driver.Live with { Revision = new string('d', 40) };
        Assert.Null(await manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token));
        Assert.Equal(6, requests.Count);
        Assert.Equal(0, driver.Writes);
    }

    [Fact]
    public async Task InstallDownloadsOnceAndConsentIsBoundToOriginalRevisionAndClients()
    {
        var driver = new FakeDriver();
        var requests = new List<string>();
        var archive = WindowsArchive();
        var manager = new FiloManager(driver, () => WindowsRelease(archive, requests.Add), Pin(archive));
        var state = await manager.StatusAsync(Token);
        Assert.Empty(requests);
        var plan = await manager.PrepareAsync(state, FiloAction.Install, Token);
        Assert.Equal("/newo-ether/filo/releases/download/v1.2.3/filo-windows-amd64.zip", Assert.Single(requests));
        Assert.Equal(1, driver.Discoveries);
        Assert.NotNull(plan);
        Assert.Equal(Apps, plan.Available);
        Assert.Equal(0, driver.Writes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(plan, []));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(plan, ["claude-desktop"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ApplyAsync(plan, ["arbitrary"]));
        var result = await manager.ApplyAsync(plan, [Apps[0]]);
        Assert.Equal(Current, result.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(plan, Apps));
        var change = await manager.PrepareAsync(result, FiloAction.Configure, Token);
        Assert.NotNull(change);
        driver.Live = result with { Clients = [Apps[1]] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(change, Apps));
        driver.Live = result with { Revision = Previous };
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(change, Apps));
        Assert.Equal(1, driver.Writes);
        Assert.Single(requests);
    }

    [Fact]
    public async Task PinnedAssetsRequireKnownDigestsAndIgnoreUpdateApiQuota()
    {
        var release = FiloRelease.Install;
        Assert.True(FiloPackage.IsRevision(release.Revision));
        Assert.NotNull(release.Pins);
        Assert.Equal(3, release.Pins.Count);
        foreach (string name in new[] { "filo-linux-arm64", "filo-linux-amd64", "filo-windows-amd64.zip" })
            Assert.Equal(32, Convert.FromHexString(release.Pins[name]).Length);
        var requests = new List<string>();
        var archive = WindowsArchive();
        using var client = WindowsRelease(archive, requests.Add);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new FiloReleases(client).AssetAsync(release, "checksums.txt", "unknown.zip", Token));
        Assert.Empty(requests);
        var driver = new FakeDriver { Live = new(FiloState.Running, Current, Apps) };
        int attempts = 0;
        var manager = new FiloManager(driver, () => ++attempts == 1
            ? new HttpClient(new Client(_ => new(HttpStatusCode.TooManyRequests)))
            : WindowsRelease(archive, requests.Add), Pin(archive));
        await Assert.ThrowsAsync<FiloRateLimitException>(() => manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token));
        driver.Live = new(FiloState.NotInstalled, "", []);
        Assert.NotNull(await manager.PrepareAsync(driver.Live, FiloAction.Install, Token));
        Assert.Single(requests);
        Assert.Equal(0, driver.Writes);
    }

    [Fact]
    public async Task OnlineUpdatePreservesSelectionAndChecksTheActualResult()
    {
        var driver = new FakeDriver { Live = new(FiloState.Running, Previous, Apps) };
        var requests = new List<string>();
        var manager = new FiloManager(driver, () => WindowsRelease(WindowsArchive(), requests.Add));
        var update = await manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token);
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(update, [Apps[0]]));
        driver.Ignore = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ApplyAsync(update, Apps));
        driver.Ignore = false;
        driver.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = manager.ApplyAsync(update, Apps);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyAsync(update, Apps));
        driver.Gate.SetResult();
        Assert.Equal(Current, (await first).Revision);
        var pairing = await manager.PairAsync(driver.Live, Token);
        Assert.DoesNotContain(pairing.Token, pairing.ToString());
        var stop = await manager.PrepareAsync(driver.Live, FiloAction.Stop, Token);
        Assert.NotNull(stop);
        var state = await manager.ApplyAsync(stop, Apps);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PairAsync(state, Token));
        var remove = await manager.PrepareAsync(state, FiloAction.Uninstall, Token);
        Assert.NotNull(remove);
        Assert.False((await manager.ApplyAsync(remove, Apps)).Installed);
        Assert.Equal(4, requests.Count);
    }

    private sealed class Client(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task ExhaustedGithubQuotaPausesOnlyNetworkChecks()
    {
        var retry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
        var driver = new FakeDriver { Live = new(FiloState.Running, Current, Apps) };
        int requests = 0;
        var manager = new FiloManager(driver, () => new HttpClient(new Client(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", retry.ToUnixTimeSeconds().ToString());
            return response;
        })));

        for (int i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<FiloRateLimitException>(() =>
                manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token));
            Assert.Equal(retry, error.RetryAt);
        }
        Assert.Equal(1, requests);
        Assert.Equal(0, driver.Writes);
        Assert.NotNull(await manager.PrepareAsync(driver.Live, FiloAction.Restart, Token));
        driver.Live = driver.Live with { Revision = Previous };
        Assert.NotNull(await manager.PrepareAsync(driver.Live, FiloAction.Configure, Token));
        await Assert.ThrowsAsync<FiloRateLimitException>(() => manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ExplicitRetryTimeWinsOverPrimaryReset(HttpStatusCode status)
    {
        var retry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 90);
        using var client = new HttpClient(new Client(_ =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.RetryAfter = new(retry);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", retry.AddHours(1).ToUnixTimeSeconds().ToString());
            return response;
        }));
        var error = await Assert.ThrowsAsync<FiloRateLimitException>(() => new FiloReleases(client).LatestAsync(Token));
        Assert.Equal(retry, error.RetryAt);
    }

    [Theory]
    [InlineData(45, 45)]
    [InlineData(null, 60)]
    public async Task SecondaryLimitUsesRequestedDelayOrOneMinute(int? seconds, int expectedWait)
    {
        using var client = new HttpClient(new Client(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (seconds.HasValue) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds.Value));
            response.Headers.Add("X-RateLimit-Remaining", "10");
            return response;
        }));
        var start = DateTimeOffset.UtcNow;
        var error = await Assert.ThrowsAsync<FiloRateLimitException>(() => new FiloReleases(client).LatestAsync(Token));
        Assert.InRange(error.RetryAt, start.AddSeconds(expectedWait), DateTimeOffset.UtcNow.AddSeconds(expectedWait));
    }

    [Fact]
    public async Task PlainForbiddenIsNotQuotaExhaustion()
    {
        using var client = new HttpClient(new Client(_ => new(HttpStatusCode.Forbidden)));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => new FiloReleases(client).LatestAsync(Token));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task GithubRedirectsAndChecksumsAreVerifiedBeforeExecution()
    {
        int calls = 0;
        using var client = new HttpClient(new Client(_ => {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://github.com.example.invalid/filo");
            return response;
        }));
        var api = new FiloReleases(client);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.LatestAsync(Token));
        Assert.Equal(1, calls);
        var manifest = new string('0', 64) + "  filo-linux-amd64\n";
        using var damaged = new HttpClient(new Client(r => new(HttpStatusCode.OK)
            { Content = new StringContent(r.RequestUri!.LocalPath.EndsWith(".txt") ? manifest : "bad binary") }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new FiloReleases(damaged).AssetAsync(new("v1.2.3", Current), "checksums-linux.txt", "filo-linux-amd64", Token));
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Verify([0, 1, 2], new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => new FiloPairing("127.0.0.1", 65536, new('a', 64)));
        Assert.Throws<InvalidDataException>(() => new FiloPairing("127.0.0.1", 7435, "invalid"));
    }

    [Theory]
    [InlineData("checksums.txt", "filo-windows-amd64.zip")]
    [InlineData("checksums-linux.txt", "filo-linux-amd64")]
    [InlineData("checksums-linux.txt", "filo-linux-arm64")]
    public async Task VerifiedAssetMatchesOneReleaseFile(string manifest, string asset)
    {
        byte[] bytes = [4, 9, 1, 11];
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        string record = $"{hash} *{asset}\r\n";
        string checks = $"{new string('0', 64)}  {asset}.old\n" + record;
        int transfers = 0, lists = 0;
        using var client = new HttpClient(new Client(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            const string prefix = "/newo-ether/filo/releases/download/v1.2.3/";
            if (path == prefix + manifest)
            {
                lists++;
                return new(HttpStatusCode.OK) { Content = new StringContent(checks) };
            }
            Assert.Equal(prefix + asset, path);
            transfers++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var releases = new FiloReleases(client);
        FiloRelease release = new("v1.2.3", Current);
        Assert.Equal(bytes, await releases.AssetAsync(release, manifest, asset, Token));
        checks += record;
        await Assert.ThrowsAsync<InvalidDataException>(() => releases.AssetAsync(release, manifest, asset, Token));
        checks = $"{hash}  {asset}.old\n";
        await Assert.ThrowsAsync<InvalidDataException>(() => releases.AssetAsync(release, manifest, asset, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => releases.AssetAsync(release, manifest, "../" + asset, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => releases.AssetAsync(release, manifest + "?v=1", asset, Token));
        Assert.Equal(1, transfers);
        Assert.Equal(3, lists);
    }

    [Fact]
    public async Task LinuxManagerControlsDisposableInstallationFromStartToFinish()
    {
        if (Environment.GetEnvironmentVariable("AGORA_VERIFY_DISPOSABLE_LINUX_FILO") != "1")
            Assert.Skip("Requires a disposable account and trusted local Filo release fixture.");
        if (!OperatingSystem.IsLinux()) return;
        var directory = Environment.GetEnvironmentVariable("AGORA_TEST_FILO_DIR");
        var revision = Environment.GetEnvironmentVariable("AGORA_TEST_FILO_REVISION");
        Assert.False(string.IsNullOrWhiteSpace(directory));
        Assert.True(FiloPackage.IsRevision(revision));
        string cpu = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "arm64" : "amd64";
        string asset = "filo-linux-" + cpu;
        string digest = Environment.GetEnvironmentVariable("AGORA_TEST_FILO_SHA256") ?? "";
        Assert.Equal(32, Convert.FromHexString(digest).Length);
        var driver = new LinuxFiloDriver();
        var manager = new FiloManager(driver, () => ReleaseClient(revision!, name =>
        {
            Assert.Contains(name, new[] { "checksums-linux.txt", asset });
            var bytes = File.ReadAllBytes(Path.Combine(directory, name));
            if (name == asset) Assert.Equal(digest.ToUpperInvariant(), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }), new("v1.2.3", revision!, new Dictionary<string, string> { [asset] = digest }));
        var state = await manager.StatusAsync(Token);
        Assert.Equal(FiloState.Running, state.State);
        Assert.Equal(["agora-desktop"], state.Clients);
        var first = await manager.PairAsync(state, Token);
        Assert.Equal("127.0.0.1", first.Address);
        Assert.Equal(19472, first.Port);
        async Task Change(FiloAction action, string[]? selection = null)
        {
            var plan = await manager.PrepareAsync(state, action, Token);
            Assert.NotNull(plan);
            state = await manager.ApplyAsync(plan, selection ?? state.Clients);
        }
        string previous = state.Revision;
        await Change(FiloAction.Upgrade);
        Assert.NotEqual(previous, state.Revision);
        Assert.Equal(["agora-desktop"], state.Clients);
        await Change(FiloAction.Configure, ["agora-desktop", "codex-desktop"]);
        await Change(FiloAction.Stop);
        await Change(FiloAction.Start);
        await Change(FiloAction.Restart);
        await Change(FiloAction.Uninstall);
        Assert.False(state.Installed);
        await Change(FiloAction.Install, ["agora-desktop"]);
        var again = await manager.PairAsync(state, Token);
        Assert.Equal(first.Port, again.Port);
        Assert.True(System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(first.Token), Convert.FromHexString(again.Token)));
    }

    [Fact]
    public async Task WindowsInstallationCanBeReadAndRediscoveredWithoutElevation()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("AGORA_VERIFY_LOCAL_FILO") != "1")
            Assert.Skip("Opt-in read-only local Windows installer check.");
        if (!OperatingSystem.IsWindows()) return;
        var driver = new WindowsFiloDriver();
        var status = await driver.InspectAsync(Token);
        Assert.True(status.Installed);
        Assert.True(status.Managed);
        var package = await driver.InstalledAsync(status.Revision, Token);
        Assert.Equal(status.Revision, package.Revision);
        var detected = await driver.DiscoverAsync(package, Token);
        Assert.Contains("agora-desktop", detected);
        await WindowsFiloDriver.InvokeAsync("Validate", status, detected, package, Token);
        var altered = package.Content.ToArray();
        altered[^4] ^= 1;
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Verify(altered, package.Digest));
        var command = WindowsFiloDriver.BuildCommand("Configure", status, detected, package,
            @"C:\user's data\test.zip", Guid.NewGuid());
        Assert.DoesNotContain("user's data", command);
        Assert.DoesNotContain("__TARGET__", command);
        Assert.Throws<InvalidDataException>(() =>
        {
            if (OperatingSystem.IsWindows()) WindowsFiloDriver.BuildCommand("Start;exit", status, detected,
                package, "", Guid.Empty);
        });
    }
}
