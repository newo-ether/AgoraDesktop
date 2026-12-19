using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private readonly object webUiGate = new();
    private WebUiService? webUi;
    public WebUiService WebUi
    {
        get
        {
            lock (webUiGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref exiting) != 0, this);
                // Only the real desktop composition root allows LAN binding and OS credentials.
                return webUi ??= new WebUiService(this, vault is WindowsProviderKeyVault);
            }
        }
    }

    private volatile string webUiThemeCss = "";
    /// <summary>The shell writes its resolved palette here; the browser reads it from /theme.css.</summary>
    public void PublishWebUiTheme(string css) => webUiThemeCss = css ?? "";
    internal string WebUiThemeCss => webUiThemeCss;

    private Task StopWebUiAsync()
    {
        lock (webUiGate) return webUi?.StopAsync() ?? Task.CompletedTask;
    }
}

public sealed partial class WebUiService
{
    private readonly DesktopRuntime runtime;
    private readonly WebUiIdentity identity;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly bool lan;
    private WebApplication? host;
    private X509Certificate2? cert;
    private CancellationTokenSource? stopping;
    private bool disposed;
    public int Port => identity.Settings.Port;
    public bool Https => identity.Settings.Https;
    public bool HasPassword => identity.Settings.Hash is not null;
    public bool Enabled => host is not null;
    public string? Fingerprint { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyList<string> Addresses { get; private set; } = [];
    public Task SetPasswordAsync(string password) => identity.SetPasswordAsync(password);

    internal WebUiService(DesktopRuntime runtime, bool lan)
    {
        this.runtime = runtime;
        this.lan = lan;
        identity = new WebUiIdentity(runtime.Paths.Root, lan ? new WindowsProviderKeyVault("AgoraDesktop.WebUI.") : null, TimeProvider.System);
    }

    private IPAddress[] AddressesToBind()
    {
        if (!lan) return [IPAddress.Loopback];
        static bool Private(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var ip = address.GetAddressBytes();
            return ip[0] == 10 || ip[0] == 192 && ip[1] == 168 ||
                ip[0] == 172 && ip[1] is >= 16 and <= 31 || ip[0] == 100 && ip[1] is >= 64 and <= 127;
        }
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(device => device.OperationalStatus == OperationalStatus.Up)
            .SelectMany(device => device.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).Where(Private).Append(IPAddress.Loopback).Distinct().ToArray();
    }

    public Task SetEnabledAsync(bool enabled) => ConfigureAsync(enabled: enabled);
    public Task SetPortAsync(int port) => ConfigureAsync(port: port);
    public Task SetHttpsAsync(bool enabled) => ConfigureAsync(https: enabled);
    public Task LoadCertificateAsync() => ConfigureAsync(load: true);
    public Task RegenerateCertificateAsync() => ConfigureAsync(regenerate: true);

    private async Task ConfigureAsync(bool? enabled = null, int? port = null, bool? https = null, bool regenerate = false, bool load = false)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var active = enabled ?? Enabled;
            if (active && !HasPassword) throw new InvalidOperationException("Set a password below to turn on WebUI.");
            if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            bool changed = port != null && port != Port || https != null && https != Https;
            if (changed) identity.SetEndpoint(port ?? Port, https ?? Https);
            if (active == Enabled && !changed && !regenerate && (!load || cert != null)) return;
            Error = null;
            if (host is not null) await StopHostAsync().ConfigureAwait(false);
            var addresses = AddressesToBind();
            if (regenerate || cert is null && (load || Https && (changed || active)))
            {
                var next = await Task.Run(() => identity.Certificate(addresses, regenerate)).ConfigureAwait(false);
                cert?.Dispose();
                cert = next;
                Fingerprint = string.Join(':', cert.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("X2")));
            }
            if (!active) return;
            await StartHostAsync(addresses).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Error = error.GetBaseException().Message;
            throw;
        }
        finally { lifecycle.Release(); }
    }

    private async Task StartHostAsync(IPAddress[] addresses)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        var port = Port;
        var secure = Https;
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 64;
            options.Limits.MaxConcurrentUpgradedConnections = 16;
            options.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            foreach (var ip in addresses)
                options.Listen(ip, port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    if (secure) listen.UseHttps(cert!);
                });
        });
        var server = builder.Build();
        var cancellation = new CancellationTokenSource();
        try
        {
            server.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(45) });
            server.Run(context => ServeAsync(context, cancellation.Token));
            await server.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            cancellation.Cancel();
            await server.DisposeAsync().ConfigureAwait(false);
            cancellation.Dispose();
            throw;
        }
        host = server;
        stopping = cancellation;
        Addresses = addresses.Select(ip => $"{(secure ? "https" : "http")}://{ip}:{port}/").ToArray();
    }

    private async Task StopHostAsync()
    {
        if (host is not { } server) return;
        host = null;
        Addresses = [];
        previews.Clear();
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var current = stopping!;
        stopping = null;
        current.Cancel();
        try { await server.StopAsync(shutdown.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    internal async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopHostAsync().ConfigureAwait(false);
            cert?.Dispose();
            cert = null;
        }
        finally { lifecycle.Release(); }
    }
}
