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
    private static HttpClient NoNetwork() => throw new InvalidOperationException("Unexpected request");

    private sealed class FakeDriver : FiloDriver
    {
        public FiloStatus Live = new(FiloState.NotInstalled, "", []);
        public int Writes;
        public bool Ignore;
        public TaskCompletionSource? Gate;
        internal override Task<FiloStatus> InspectAsync(CancellationToken cancel) => Task.FromResult(Live);
        internal override Task<FiloPayload?> BundledAsync(CancellationToken cancel) =>
            Task.FromResult<FiloPayload?>(new([], Current, new HashSet<string> { Previous }));
        internal override Task<FiloPayload> DownloadAsync(FiloReleases releases, FiloRelease release, CancellationToken cancel) =>
            throw new NotImplementedException();
        internal override Task<string[]> DiscoverAsync(FiloPayload payload, CancellationToken cancel) => Task.FromResult(Apps);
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

    [Fact]
    public void PackedWindowsInstallerRequiresOneCompleteBoundedVerifiedArchive()
    {
        string[] paths = ["Install-Filo.ps1", "scripts/install.ps1", "scripts/windows/Uninstall-Transaction.ps1",
            "tools/filo.exe", "tools/filo-codex-shim.exe", "tools/nssm.exe", "tools/FiloBackground.exe"];
        byte[] fixture = [1, 2, 3];
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fixture));
        var manifest = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            revision = Current, managementVersion = 1, files = paths.Select(path => new { path, sha256 = digest })
        });
        byte[] Resource(bool corrupt)
        {
            using var data = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(data, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                foreach (var path in paths.Append("manifest.json"))
                {
                    var item = archive.CreateEntry($"filo-windows-{Current}/{path}", System.IO.Compression.CompressionLevel.NoCompression);
                    using var output = item.Open();
                    output.Write(path == "manifest.json" ? manifest : corrupt ? new byte[] { 0 } : fixture);
                }
            }
            var zip = data.ToArray();
            using var result = new MemoryStream();
            using var writer = new BinaryWriter(result);
            writer.Write(zip.Length);
            writer.Write(System.Security.Cryptography.SHA256.HashData(zip));
            using (var compressor = new System.IO.Compression.BrotliStream(result, System.IO.Compression.CompressionLevel.Fastest, true))
                compressor.Write(zip);
            return result.ToArray();
        }
        var good = Resource(false);
        var package = WindowsFiloArchive.Unpack(good);
        Assert.Equal(Current, package.Identity.Revision);
        Assert.True(package.Identity.Managed);
        Assert.Equal(paths.Length, package.Identity.Files.Count);
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack(Resource(true)));
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack(good[..35]));
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack(good[..^1]));
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack([.. good, 0]));
        foreach (int length in new[] { -1, 0, package.Archive.Length - 1, package.Archive.Length + 1, FiloPackage.MaxArchive + 1 })
        {
            byte[] changed = good.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(changed, length);
            Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack(changed));
        }
        good[4] ^= 1;
        Assert.Throws<InvalidDataException>(() => WindowsFiloArchive.Unpack(good));
    }

    [Fact]
    public async Task DiscoveryIsOfflineAndConsentIsBoundToOriginalRevisionAndClients()
    {
        var driver = new FakeDriver();
        var manager = new FiloManager(driver, NoNetwork);
        var plan = await manager.PrepareAsync(await manager.StatusAsync(Token), FiloAction.Install, Token);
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
    }

    [Fact]
    public async Task LocalUpdatePreservesSelectionAndChecksTheActualResult()
    {
        var driver = new FakeDriver { Live = new(FiloState.Running, Previous, Apps) };
        var manager = new FiloManager(driver, NoNetwork);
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
        var local = await manager.PrepareAsync(driver.Live, FiloAction.Upgrade, Token);
        Assert.Equal(Current, local?.Target);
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
            Assert.Skip("Requires a pre-seeded disposable account and embedded Filo update.");
        if (!OperatingSystem.IsLinux()) return;
        var driver = new LinuxFiloDriver();
        var manager = new FiloManager(driver, NoNetwork);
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
