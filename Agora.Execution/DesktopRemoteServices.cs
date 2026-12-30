namespace Agora.Execution;

/// <summary>
/// The interactive shell opts into Filo. WebUI is lazy even for headless runtimes.
/// Stopping either listener can reenter exit, so publish a single close task before
/// notifying either service. A settings flush must not extend network admission.
/// </summary>
public sealed class DesktopRemoteServices
{
    private readonly DesktopRuntime runtime;
    private readonly bool allowLan;
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private WebUiService? webUi;
    private IAsyncDisposable? filo;
    private Task? closing;

    internal DesktopRemoteServices(DesktopRuntime runtime, bool allowLan)
    {
        this.runtime = runtime;
        this.allowLan = allowLan;
        Stopping = stopping.Token;
    }

    internal CancellationToken Stopping { get; }
    internal bool IsClosing => Stopping.IsCancellationRequested;

    private volatile string webUiThemeCss = "";
    /// <summary>The shell writes its resolved palette here; the browser reads it from /theme.css.</summary>
    internal void PublishWebUiTheme(string css) => webUiThemeCss = css ?? "";
    internal string WebUiThemeCss => webUiThemeCss;

    private volatile Sync.PeerSyncService? browserSync;
    internal event Action? BrowserSyncChanged;

    // The native window restores the pairing asynchronously, possibly after the browser connects.
    internal Sync.PeerSyncService? BrowserSync
    {
        get => browserSync;
        set
        {
            if (ReferenceEquals(browserSync, value)) return;
            if (browserSync is { } old) old.Changed -= ReportBrowserSync;
            browserSync = value;
            if (value != null) value.Changed += ReportBrowserSync;
            ReportBrowserSync();
        }
    }

    private void ReportBrowserSync() => BrowserSyncChanged?.Invoke();

    public Agora.Storage.NewChatPolicy NewChatPolicy => runtime.Store.NewChatSync;

    // The window owns the resulting service and drains it on close.
    public Sync.PeerSyncService CreatePeerService() =>
        new(runtime.Store, Path.Combine(runtime.Paths.Root, "peer-sync"), runtime);

    public WebUiService WebUi
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing != null, this);
                return webUi ??= new WebUiService(runtime.Paths.Root, allowLan, runtime.Store, runtime.MarkdownMedia,
                    Stopping, () => WebUiThemeCss, (socket, session) => new WebBrowserSession(runtime, socket, session));
            }
        }
    }

    public void WatchFilo() => WatchFilo(FiloRemoteServer.Watch);

    internal void WatchFilo(Func<DesktopRuntime, IAsyncDisposable> start)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing != null, this);
            filo ??= start(runtime);
        }
    }

    public Task CloseAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (closing != null) return closing;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = completion.Task;
        }
        _ = DrainAsync(completion);
        return completion.Task;
    }

    private async Task DrainAsync(TaskCompletionSource completion)
    {
        try
        {
            // CancelAsync signals synchronously, without running observers under the gate.
            var cancelled = stopping.CancelAsync();
            await Task.WhenAll(cancelled, CloseFiloAsync(), webUi?.StopAsync() ?? Task.CompletedTask)
                .ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { stopping.Dispose(); }
    }

    private async Task CloseFiloAsync()
    {
        if (filo != null) await filo.DisposeAsync().ConfigureAwait(false);
    }
}
