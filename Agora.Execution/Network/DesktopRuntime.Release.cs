using System.Net;
using System.Text.Json;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    // Local opt-in only. Importing phone preferences must not schedule a network request.
    public bool DesktopAutoUpdate => ReadSwitch("desktopAutoUpdateCheck", false);
    private int checkingRelease;

    public async Task<Version?> CheckDesktopReleaseAsync(bool automatic, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref checkingRelease, 1) != 0) return null;
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var root = Settings.Read().Element;
            if (automatic && (!DesktopAutoUpdate || root.TryGetProperty("desktopLastUpdateCheck", out var last)
                && last.TryGetInt64(out long seconds) && now - seconds is >= 0 and < 86400)) return null;
            Settings.Update(value => value["desktopLastUpdateCheck"] = now);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/newo-ether/AgoraDesktop/releases/latest");
            request.Headers.UserAgent.ParseAdd("AgoraDesktop/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(2_097_152, timeout.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false));
            string? tag = json.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            return Version.TryParse(tag, out var version) ? version : throw new InvalidDataException("Invalid release version.");
        }
        finally { Volatile.Write(ref checkingRelease, 0); }
    }
}
