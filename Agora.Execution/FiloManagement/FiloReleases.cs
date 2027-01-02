using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution.FiloManagement;

internal sealed record FiloRelease(string Version, string Revision, IReadOnlyDictionary<string, string>? Pins = null)
{
    // First install does not need the GitHub API. Update all assets and the tag commit together.
    internal static readonly FiloRelease Install = new("v0.6.2", "f5e37ee642c128715e89f98c03f0d4cf593a76b8",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["filo-windows-amd64.zip"] = "5cf12dcbd491300928b2c2c6f8e9aba96fa0be003e16358dc4f5cc6d5b25f693",
            ["filo-linux-amd64"] = "8fcde301a44eac9574489ffb03ee88b3ba33a7a6992a1f4059e295f81a6ca1c0",
            ["filo-linux-arm64"] = "d08541c50a0a8cd818712161a7015c2868592e2ebc8a5ee704f6c2c8b9ec81bd"
        });
}

/// <summary>The public release endpoint declined a request until the indicated time.</summary>
public sealed class FiloRateLimitException : HttpRequestException
{
    public DateTimeOffset RetryAt { get; }

    internal FiloRateLimitException(HttpStatusCode status, DateTimeOffset retryAt)
        : base("GitHub is temporarily limiting requests.", null, status) => RetryAt = retryAt;

    internal static void Check(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)) return;
        var headers = response.Headers;
        var retry = headers.RetryAfter;
        bool exhausted = headers.TryGetValues("X-RateLimit-Remaining", out var values) && values.Contains("0");
        if (!exhausted && retry == null && response.StatusCode != HttpStatusCode.TooManyRequests) return;

        // A secondary limit can have a Retry-After even with plenty of primary quota left.
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? after = retry?.Date;
        if (retry?.Delta is { } delay) after = now + delay;
        if (after == null && exhausted && headers.TryGetValues("X-RateLimit-Reset", out var resets) &&
            long.TryParse(resets.FirstOrDefault(), out var seconds) && seconds is > 0 and <= 253402300799)
            after = DateTimeOffset.FromUnixTimeSeconds(seconds);
        throw new FiloRateLimitException(response.StatusCode, after > now ? after.Value : now.AddMinutes(1));
    }
}

// Use the application's normal proxy-aware transport. Never upload an installed
// revision, client list, pairing information or native user identity to check a release.
internal sealed class FiloReleases(HttpClient http)
{
    private const string Api = "https://api.github.com/repos/newo-ether/filo";
    private const string Assets = "https://github.com/newo-ether/filo/releases/download/";

    internal async Task<FiloRelease> LatestAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var info = JsonDocument.Parse(await GetAsync(Api + "/releases/latest", 1 << 20, deadline.Token));
        var release = info.RootElement;
        string version = release.GetProperty("tag_name").GetString() ?? "";
        if (release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean() ||
            !ValidVersion(version)) throw new InvalidDataException();
        var sha = Encoding.ASCII.GetString(await GetAsync(Api + "/commits/" + version, 128,
            deadline.Token, "application/vnd.github.sha")).Trim();
        if (!FiloPackage.IsRevision(sha)) throw new InvalidDataException();
        return new(version, sha);
    }

    // Drivers select the archive or executable and its checksum list.
    // The same host, size, timeout and digest checks apply to both.
    internal async Task<byte[]> AssetAsync(FiloRelease release, string manifest, string asset, CancellationToken token)
    {
        if (!ValidVersion(release.Version) || !FiloPackage.IsRevision(release.Revision) ||
            !ValidAssetName(manifest) || !ValidAssetName(asset)) throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        string prefix = Assets + release.Version + "/";
        string digest;
        if (release.Pins is { } pins)
        {
            if (!pins.TryGetValue(asset, out var pin) || pin.Length != 64 || !pin.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Missing or invalid Filo release pin.");
            digest = pin;
        }
        else
        {
            var sums = Encoding.UTF8.GetString(await GetAsync(prefix + manifest, 65536, timeout.Token));
            var rows = Regex.Matches(sums, @"(?m)^([a-fA-F0-9]{64})[ \t]+\*?" + Regex.Escape(asset) + @"\r?$");
            if (rows.Count != 1) throw new InvalidDataException("Missing or ambiguous Filo checksum.");
            digest = rows[0].Groups[1].Value;
        }
        var bytes = await GetAsync(prefix + asset, FiloPackage.MaxArchive, timeout.Token);
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Security.Cryptography.SHA256.HashData(bytes), Convert.FromHexString(digest)))
            throw new InvalidDataException("Unexpected Filo checksum.");
        return bytes;
    }

    private static bool ValidAssetName(string name) => name.Length is > 0 and <= 128 &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static bool ValidVersion(string tag) =>
        Regex.IsMatch(tag, @"\Av[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z");

    private static bool Official(Uri target) =>
        target.Scheme == Uri.UriSchemeHttps && target.Port == 443 && target.UserInfo.Length == 0 &&
        target.Host is "api.github.com" or "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";

    private async Task<byte[]> GetAsync(string url, int limit, CancellationToken token, string? accept = null)
    {
        var uri = new Uri(url);
        for (int attempt = 0; attempt <= 5; ++attempt)
        {
            if (!Official(uri)) throw new InvalidDataException("Unexpected Filo release host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("AgoraDesktop/1.0");
            if (accept != null) request.Headers.Accept.ParseAdd(accept);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                uri = new Uri(uri, next);
                continue;
            }
            FiloRateLimitException.Check(response);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
            using var result = new MemoryStream();
            using var body = await response.Content.ReadAsStreamAsync(token);
            byte[] buffer = new byte[65536];
            int count;
            while ((count = await body.ReadAsync(buffer, token)) > 0)
            {
                if (count + result.Length > limit) throw new InvalidDataException();
                result.Write(buffer, 0, count);
            }
            if (result.Length == 0 || response.Content.Headers.ContentLength is { } length && result.Length != length)
                throw new InvalidDataException("Incomplete Filo release response.");
            return result.ToArray();
        }
        throw new InvalidDataException("Too many Filo release redirects.");
    }
}
