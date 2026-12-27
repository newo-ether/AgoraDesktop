using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia;

namespace AgoraDesktop;

internal abstract class HtmlBrowser : IDisposable
{
    internal abstract nint Host { get; }
    internal string Stage { get; set; } = "environment";
    internal bool Visible { get; set; }
    public abstract Task StartAsync(Action<double>? wheel);
    public abstract Task<MemoryStream> CaptureAsync();
    public abstract void Show(bool visible);
    public abstract void Position(Rect viewport, Rect clipped, double scale);
    public abstract void Dispose();
    internal abstract Task<string> EvaluateFixtureAsync(string script);
    internal abstract Task WheelFixtureAsync(double delta, int y);

    internal static Uri? ExternalLink(string url, bool userInitiated, bool redirected) =>
        userInitiated && !redirected && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Host.Length > 0 &&
        !uri.IdnHost.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) ? uri : null;

    private readonly string token = Guid.NewGuid().ToString("N");

    // The trusted wrapper only accepts a single bounded wheel delta from its child.
    // Install before page scripts, with a fresh token in the closure per browser.
    // There is no WebView messaging, host object or general script callback.
    protected void OnTitle(string title, Action<double> wheel)
    {
        if (!title.StartsWith(token, StringComparison.Ordinal) || title.Length > 92) return;
        int end = title.IndexOf(':', token.Length);
        if (end < 0 || !double.TryParse(title.AsSpan(token.Length, end - token.Length), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double total) || !double.IsFinite(total)) return;
        var delta = total - _wheelTotal;
        _wheelTotal = total;
        if (delta == 0 || !Visible) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Visible) wheel(Math.Clamp(delta, -12, 12));
        }, DispatcherPriority.Input);
    }

    protected string WheelScript(string targetOrigin) =>
        $$"""
            (() => {
              const token = '{{token}}';
              if (window === top) {
                let seq=0, total=0;
                window.addEventListener('message', e => {
                    if (e.source !== frames[0] || e.data?.token !== token ||
                        !Number.isFinite(e.data.ticks) || Math.abs(e.data.ticks) > 12) return;
                    total += e.data.ticks;
                    document.title = token + total + ':' + (++seq);
                });
              } else {
                const send = parent.postMessage.bind(parent);
                window.addEventListener('wheel', e => {
                    if (!e.isTrusted || e.ctrlKey || e.altKey || e.shiftKey || e.metaKey ||
                        !e.deltaY || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return;
                    for (const node of e.composedPath()) {
                        if (!(node instanceof Element)) continue;
                        const style = getComputedStyle(node);
                        const root = node === document.scrollingElement;
                        if (!/^(auto|scroll|overlay)$/.test(style.overflowY) &&
                            !(root && style.overflowY === 'visible')) continue;
                        const range = node.scrollHeight - node.clientHeight;
                        if (range <= 0) continue;
                        const reverse = style.flexDirection === 'column-reverse';
                        const offset = node.scrollTop + (reverse ? range : 0);
                        if (e.deltaY < 0 ? offset > 0.5 : offset < range - 0.5) return;
                    }
                    if (e.cancelable) e.preventDefault();
                    e.stopImmediatePropagation();
                    const ticks = e.wheelDeltaY ? e.wheelDeltaY / 120 :
                        -e.deltaY / (e.deltaMode === 1 ? 3 : e.deltaMode === 2 ? 1 : 100);
                    send({token, ticks}, "{{targetOrigin}}");
                }, {capture:true, passive:false});
              }
            })();
            """;

    private double _wheelTotal;

}
