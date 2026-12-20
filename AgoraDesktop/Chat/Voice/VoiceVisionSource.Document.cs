using System;
using System.Net;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace AgoraDesktop;

internal sealed partial class VoiceVisionSource
{
    internal const string ShareScreenIcon = "M20 18c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2H4c-1.1 0-2 .9-2 2v10c0 1.1.89 2 2 2H1c-.55 0-1 .45-1 1s.45 1 1 1h22c.55 0 1-.45 1-1s-.45-1-1-1h-3zm-7-3.53v-2.19c-2.78 0-4.61.85-6 2.72.56-2.67 2.11-5.33 6-5.87V7l3.61 3.36c.21.2.21.53 0 .73L13 14.47z";

    private static string Headers(bool screen) =>
        "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
        "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
        "media-src blob:; base-uri 'none'; frame-ancestors 'none'; form-action 'none'\r\n" +
        "Permissions-Policy: microphone=(), geolocation=(), " +
        (screen ? "camera=(), display-capture=(self)" : "camera=(self), display-capture=()");

    private static Color Role(Window owner, string name) =>
        owner.TryFindResource(name, owner.ActualThemeVariant, out var resource) && resource is ISolidColorBrush brush
            ? brush.Color
            : DesktopPalette.Read("NORDIC", "TONAL_SPOT", owner.ActualThemeVariant == ThemeVariant.Dark)
                [DesktopPalette.RoleNames.ToList().IndexOf(name)];

    private static string ThemeScript(Window owner)
    {
        string Css(string name)
        {
            var color = Role(owner, name);
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }
        return $$"""
            document.documentElement.style.cssText =
                '--muted:{{Css("Muted")}};--surface:{{Css("Surface")}};--ink:{{Css("OnSurface")}};--accent:{{Css("Primary")}};' +
                '--onAccent:{{Css("OnPrimary")}};--card:{{Css("SurfaceContainer")}};--error:{{Css("Error")}}';
            """;
    }

    private static string Document(Window owner, bool screen)
    {
        static string Label(string key) => WebUtility.HtmlEncode(UiText.Get(key));
        return $$"""
            <!doctype html>
            <html dir="{{(UiText.Language == "ar" ? "rtl" : "ltr")}}">
            <meta charset="utf-8">
            <script>{{ThemeScript(owner)}}</script>
            <style>
              * { box-sizing:border-box }
              body { margin:0; height:100dvh; padding:14px; background:var(--surface); color:var(--ink);
                     display:flex; flex-direction:column; gap:12px; font:500 14px/1.25 "Segoe UI Variable",sans-serif }
              main { display:grid; place-items:center; background:var(--card); border-radius:22px;
                     overflow:hidden; position:relative; flex:1; min-height:0 }
              video { width:100%; height:100%; object-fit:contain; position:absolute; inset:0 }
              p { color:var(--muted); margin:0; font-size:13px; text-align:center }
              footer { display:flex; justify-content:center; align-items:center; gap:8px; flex-wrap:wrap }
              button { border:0; border-radius:40px; font:inherit; min-height:40px; padding:9px 16px;
                       cursor:pointer; background:var(--accent); color:var(--onAccent) }
              button:hover { filter:brightness(.91) }
              button:active { transform:scale(.97) }
              button:disabled { opacity:.45; cursor:wait }
              #stop { background:var(--card); color:var(--error) }
              #error { color:var(--error); background:var(--card); border-radius:16px;
                       padding:8px 12px; text-align:center; margin:0 20px; position:relative }
              svg { width:48px; height:48px; color:var(--ink); opacity:.35 }
            </style>
            <main>
              <svg id="idle" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
                <path d="{{(screen ? ShareScreenIcon : WebChatIcons.Video)}}"/>
              </svg>
              <video autoplay muted playsinline hidden></video>
              <div role="alert" id="error" hidden>{{Label("Unable to start video. Please try again.")}}</div>
            </main>
            <p>{{Label("A snapshot is attached when you finish speaking.")}}</p>
            <footer>
              <button id="start">{{Label(screen ? "Choose screen" : "Start camera")}}</button>
              <button id="next" hidden>{{Label("Switch camera")}}</button>
              <button id="stop">{{Label("Stop sharing")}}</button>
            </footer>
            <script>
              'use strict';
              const screenMode = {{(screen ? "true" : "false")}};
              const video = document.querySelector('video'), start = document.querySelector('#start');
              const next = document.querySelector('#next'), stop = document.querySelector('#stop');
              const idle = document.querySelector('#idle'), error = document.querySelector('#error');
              let stream = null, ended = false, cameras = [], switching = false;
              function release() {
                if (stream) for (const track of stream.getTracks()) track.stop();
                stream = video.srcObject = null;
                video.hidden = true;
              }
              function finish() {
                if (ended) return;
                ended = true;
                release();
                window.chrome.webview.postMessage('ended');
              }
              async function acquire(event) {
                if (ended || switching || !event.isTrusted) return;
                switching = start.disabled = next.disabled = true;
                error.hidden = true;
                let candidate = null;
                try {
                  const current = stream?.getVideoTracks()[0]?.getSettings().deviceId;
                  const alternate = cameras[(cameras.indexOf(current) + 1) % cameras.length];
                  const camera = alternate ? {deviceId:{exact:alternate} } : {width:{ideal:1280},height:{ideal:720} };
                  candidate = screenMode
                    ? await navigator.mediaDevices.getDisplayMedia({video:true,audio:false})
                    : await navigator.mediaDevices.getUserMedia({video:camera,audio:false});
                  if (ended) { candidate.getTracks().forEach(t=>t.stop()); return; }
                  const track = candidate.getVideoTracks()[0];
                  if (!track || track.readyState !== 'live') throw Error();
                  release();
                  stream = candidate;
                  track.onended = () => { if (stream === candidate) finish(); };
                  video.srcObject = candidate;
                  video.hidden = false;
                  idle.style.display = 'none';
                  await video.play();
                  if (ended) return;
                  start.hidden = true;
                  window.chrome.webview.postMessage('ready');
                  if (!screenMode) {
                    const devices = await navigator.mediaDevices.enumerateDevices().catch(() => []);
                    cameras = devices.filter(d=>d.kind === 'videoinput' && d.deviceId).map(d=>d.deviceId);
                    next.hidden = cameras.length < 2;
                  }
                } catch {
                  if (candidate) candidate.getTracks().forEach(t=>t.stop());
                  if (stream === candidate) release();
                  error.hidden = false;
                  if (!stream) {
                    start.hidden = false;
                    next.hidden = true;
                    idle.style.display = 'none';
                  }
                } finally {
                  switching = start.disabled = next.disabled = false;
                }
              }
              start.onclick = next.onclick = acquire;
              stop.onclick = finish;
              window.addEventListener('pagehide', release);
              window.currentFrame = () => {
                const track = stream?.getVideoTracks()[0];
                if (ended || switching || !track || track.muted || track.readyState !== 'live' ||
                    video.readyState < 2 || !video.videoWidth || !video.videoHeight) return null;
                const canvas = document.createElement('canvas');
                const scale = Math.min(1, 1280 / Math.max(video.videoWidth, video.videoHeight));
                canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
                canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
                canvas.getContext('2d',{alpha:false}).drawImage(video,0,0,canvas.width,canvas.height);
                return canvas.toDataURL('image/jpeg',0.84).split(',')[1];
              };
            </script>
            </html>
            """;
    }
}
