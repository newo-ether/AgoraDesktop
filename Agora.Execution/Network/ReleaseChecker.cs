using Agora.Storage;
using System.Text.Json;

namespace Agora.Execution;

public sealed record DesktopUpdateInfo(string Version, string Url, string Body);

internal sealed class ReleaseChecker(DesktopSettingsStore settings, HttpClient http)
{
    // Keep the desktop timestamp and explicit preference local to this installation.
    public bool DesktopAutoUpdate => !settings.Read().Element.TryGetProperty("desktopAutoUpdateCheck", out var value) ||
        value.GetBoolean();
    private int checkingRelease;

    // Android util/UpdateChecker.compareVersions: compare dot-separated numeric segments;
    // a missing or non-numeric segment counts as zero.
    internal static int CompareVersions(string a, string b)
    {
        string[] partsA = a.Split('.');
        string[] partsB = b.Split('.');
        int max = Math.Max(partsA.Length, partsB.Length);
        for (int i = 0; i < max; i++)
        {
            int va = i < partsA.Length && int.TryParse(partsA[i], out int pa) ? pa : 0;
            int vb = i < partsB.Length && int.TryParse(partsB[i], out int pb) ? pb : 0;
            if (va != vb) return va - vb;
        }
        return 0;
    }

    // Android util/UpdateChecker.check: only a newer release yields an update; any failure is
    // reported as "no update", matching the Compose caller that falls back to up to date.
    public async Task<DesktopUpdateInfo?> CheckDesktopUpdateAsync(string currentVersion, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref checkingRelease, 1) != 0) return null;
        try { return await RequestLatestReleaseAsync(currentVersion, token).ConfigureAwait(false); }
        finally { Volatile.Write(ref checkingRelease, 0); }
    }

    // Android StartupMaintenanceCoordinator: the launch check honors the switch and runs at most
    // once per day; the timestamp is written before the request so a failure still counts as today's check.
    public async Task<DesktopUpdateInfo?> CheckDesktopUpdateIfDueAsync(string currentVersion, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref checkingRelease, 1) != 0) return null;
        try
        {
            if (!DesktopAutoUpdate) return null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var root = settings.Read().Element;
            if (root.TryGetProperty("desktopLastUpdateCheck", out var last) && last.TryGetInt64(out long seconds)
                && now - seconds is >= 0 and < 86400) return null;
            settings.Update(value => value["desktopLastUpdateCheck"] = now);
            return await RequestLatestReleaseAsync(currentVersion, token).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref checkingRelease, 0); }
    }

    private async Task<DesktopUpdateInfo?> RequestLatestReleaseAsync(string currentVersion, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/newo-ether/AgoraDesktop/releases/latest");
            request.Headers.UserAgent.ParseAdd("AgoraDesktop/1.0");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(2_097_152, timeout.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string? tag = root.TryGetProperty("tag_name", out var tagField) && tagField.ValueKind == JsonValueKind.String ? tagField.GetString() : null;
            string? url = root.TryGetProperty("html_url", out var urlField) && urlField.ValueKind == JsonValueKind.String ? urlField.GetString() : null;
            string? notes = root.TryGetProperty("body", out var bodyField) && bodyField.ValueKind == JsonValueKind.String ? bodyField.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(url)) return null;
            string latest = tag.StartsWith("v", StringComparison.Ordinal) ? tag[1..] : tag;
            if (CompareVersions(latest, currentVersion) <= 0) return null;
            return new DesktopUpdateInfo(latest, url, notes ?? "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
}
