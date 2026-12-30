using Renci.SshNet;
using System.Text.Json;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public bool LocalShellEnabled => ReadSwitch("localShellEnabled", false);
    public ShellDeviceCatalog ShellDevices { get; }
    public IReadOnlyList<ConchServerConfiguration> ConchConfigurations =>
        ShellDevices.Read().Select(entry => entry.Conch).OfType<ConchServerConfiguration>().ToArray();
    public bool HasConchSession(string id) => ShellDevices.Read().Any(entry => entry.Conch?.Id == id && entry.Configured);
    public void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null, bool replaceProtocol = false) =>
        ShellDevices.SaveConch(configuration, sessionKey, replaceProtocol);
    public void RemoveConch(string id) => ShellDevices.Remove(false, id);

    // The run owns a foreground job beyond individual poll timeouts. Stop
    // waits for cancellation callbacks, while application exit leaves the
    // remote job intact. This synchronous callback is the run drain barrier.
    private void OwnForegroundJob(ConchClient client, string jobId, CancellationToken token)
    {
        token.UnsafeRegister(_ =>
        {
            if (Volatile.Read(ref exiting) != 0) return;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { client.PostAsync("/jobs/stop", new(JsonSerializer.Serialize(new { job_id = jobId })), stop.Token).GetAwaiter().GetResult(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Remote stop outcome unknown ({0})", error.GetType().Name); }
        }, null);
    }

    public IReadOnlyList<SshServerConfiguration> SshConfigurations =>
        ShellDevices.Read().Select(entry => entry.Ssh).OfType<SshServerConfiguration>().ToArray();
    public bool HasSshSession(string id) => ShellDevices.HasSshSession(id);
    public bool UsesSshPrivateKey(string id) => ShellDevices.Read().Any(entry => entry.Ssh?.Id == id && entry.UsesPrivateKey);
    public void SaveSsh(SshServerConfiguration server, string? password = null, string? privateKey = null, string? passphrase = null,
        bool replaceProtocol = false) => ShellDevices.SaveSsh(server, password, privateKey, passphrase, replaceProtocol);
    public void RemoveSsh(string id) => ShellDevices.Remove(true, id);

    // Capture the key at transport negotiation and reject the connection before authentication.
    public static async Task<string> ProbeSshFingerprintAsync(string host, int port, CancellationToken token)
    {
        using var ssh = new SshClient(host, port, "probe", "");
        string? fingerprint = null;
        ssh.HostKeyReceived += (_, e) => { fingerprint = "SHA256:" + e.FingerPrintSHA256; e.CanTrust = false; };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try { await ssh.ConnectAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception) when (fingerprint is not null && !limit.IsCancellationRequested) { return fingerprint; }
        throw new IOException("Could not capture the SSH host key.");
    }
}
