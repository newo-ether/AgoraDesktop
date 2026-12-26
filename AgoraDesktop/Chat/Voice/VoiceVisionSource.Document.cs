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
              [hidden] { display:none!important }
              body { margin:0; height:100dvh; padding:16px; background:var(--surface); color:var(--ink);
                     display:flex; flex-direction:column; gap:14px; font:500 14px/1.4 "Segoe UI Variable",sans-serif }
              main { display:grid; place-items:center; background:var(--card); border-radius:24px;
                     overflow:hidden; position:relative; flex:1; min-height:80px; isolation:isolate }
              main::before { content:""; position:absolute; inset:0; z-index:-1;
                  background:radial-gradient(ellipse at 50% 30%,color-mix(in srgb,var(--accent) 12%,transparent),transparent 80%) }
              video { background:#101114; width:100%; height:100%; object-fit:contain; position:absolute; inset:0 }
              #idle { display:grid; justify-items:center; gap:14px; text-align:center }
              #idle span { display:grid; place-items:center; width:72px; height:72px; border-radius:26px;
                  color:var(--accent); background:color-mix(in srgb,var(--accent) 13%,var(--card)) }
              #idle svg { width:34px; height:34px }
              strong { font-size:20px; font-weight:650 }
              #status { position:absolute; inset-block-start:12px; inset-inline-start:12px; max-width:calc(100% - 24px);
                  border-radius:32px; background:#111a; color:white; font-size:12px; font-weight:600;
                  display:flex; align-items:center; gap:8px; padding:6px 12px; backdrop-filter:blur(12px) }
              #status::before { content:""; display:block; flex:none; width:8px; height:8px; background:#77e6b8; border-radius:50% }
              p { display:flex; align-items:center; gap:10px; color:var(--muted); margin:0 6px; font-size:13px }
              p svg,button svg { width:18px; height:18px; flex:none }
              footer { display:flex; justify-content:flex-end; align-items:center; gap:8px }
              button { border:0; border-radius:40px; font:inherit; font-weight:600; min-height:42px; padding:10px 18px;
                       cursor:pointer; background:var(--accent); color:var(--onAccent);
                       display:flex; align-items:center; justify-content:center; gap:8px }
              button:hover { filter:brightness(.93) }
              button:active { transform:scale(.98) }
              button:focus-visible { outline:2px solid var(--accent); outline-offset:3px }
              button:disabled { opacity:.5; cursor:wait }
              #stop { background:var(--card); color:var(--ink) }
              body.live #stop { background:color-mix(in srgb,var(--error) 12%,var(--surface)); color:var(--error); order:2 }
              #next { background:var(--card); color:var(--ink); margin-inline-end:auto }
              #error { color:var(--error); background:var(--surface); border-radius:16px;
                       padding:10px 14px; text-align:center; margin:0 16px; position:relative }
              @media (max-height:300px) { body { gap:9px; padding:12px } #idle { gap:6px }
                  #idle span { width:48px; height:48px; border-radius:18px } #idle svg { width:24px; height:24px } }
              @media (max-width:440px) { button { padding:9px 13px; font-size:13px } }
            </style>
            <main>
              <div id="idle"><span><svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
                <path d="{{(screen ? ShareScreenIcon : WebChatIcons.Video)}}"/>
              </svg></span><strong>{{Label(screen ? "Share screen" : "Live camera")}}</strong></div>
              <video autoplay muted playsinline hidden></video>
              <div id="status" role="status" hidden>{{Label(screen ? "Sharing screen" : "Live camera")}}</div>
              <div role="alert" id="error" hidden>{{Label("Unable to start video. Please try again.")}}</div>
            </main>
            <p><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">
              <circle cx="12" cy="12" r="9"/><path d="M12 11v6m0-10v2"/></svg>
              {{Label("A snapshot is attached when you finish speaking.")}}</p>
            <footer>
              <button id="stop">{{Label("Cancel")}}</button>
              <button id="start"><svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
                <path d="{{(screen ? ShareScreenIcon : WebChatIcons.Video)}}"/></svg>{{Label(screen ? "Choose screen" : "Start camera")}}</button>
              <button id="next" hidden>{{Label("Switch camera")}}</button>
            </footer>
            <script>
              'use strict';
              const screenMode = {{(screen ? "true" : "false")}};
              const video = document.querySelector('video'), start = document.querySelector('#start');
              const next = document.querySelector('#next'), stop = document.querySelector('#stop');
              const idle = document.querySelector('#idle'), error = document.querySelector('#error');
              const statusBadge = document.querySelector('#status');
              const cancelLabel = stop.textContent;
              const stopLabel = {{System.Text.Json.JsonSerializer.Serialize(UiText.Get("Stop sharing"))}};
              function setLive(live) {
                document.body.classList.toggle("live", live);
                statusBadge.hidden = !live;
                stop.textContent = live ? stopLabel : cancelLabel;
              }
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
                  setLive(true);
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
                    setLive(false);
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
