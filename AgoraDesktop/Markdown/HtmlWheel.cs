using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace AgoraDesktop;

internal sealed partial class HtmlBrowser
{
    // The trusted wrapper only accepts a single bounded wheel delta from its child.
    // Install before page scripts, with a fresh token in the closure per browser.
    // There is no WebView messaging, host object or general script callback.
    private async Task InstallWheelAsync(CoreWebView2 web, Action<double> wheel)
    {
        var token = Guid.NewGuid().ToString("N");
        web.DocumentTitleChanged += (_, _) =>
        {
            if (_disposed) return;
            var title = web.DocumentTitle;
            if (!title.StartsWith(token, StringComparison.Ordinal) || title.Length > 92) return;
            int end = title.IndexOf(':', token.Length);
            if (end < 0 || !double.TryParse(title.AsSpan(token.Length, end - token.Length), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double total) || !double.IsFinite(total)) return;
            var delta = total - _wheelTotal;
            _wheelTotal = total;
            if (delta == 0 || !Visible) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) wheel(Math.Clamp(delta, -12, 12));
            }, DispatcherPriority.Input);
        };
        string source = $$"""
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
                    send({token, ticks}, "{{_resources.Root}}");
                }, {capture:true, passive:false});
              }
            })();
            """;
        await web.AddScriptToExecuteOnDocumentCreatedAsync(source);
    }

    private double _wheelTotal;

    internal Task<string> WheelFixtureAsync(double delta, int y) =>
        _controller!.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type = "mouseWheel", x = 35, y, deltaX = 0, deltaY = delta }));
}
