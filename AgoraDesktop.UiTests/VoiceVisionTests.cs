using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    internal static async Task CheckVisionAsync()
    {
        var owner = new Window { Width = 520, Height = 400, ShowInTaskbar = false };
        owner.Show();
        try
        {
            foreach (var screen in new[] { false, true })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var token = timeout.Token;
                using var source = new VoiceVisionSource();
                int ended = 0;
                source.Ended += () => ended++;
                var start = source.StartAsync(owner, screen, token);
                // Reach the private controller only in this test. The application exposes no
                // arbitrary script entry point into the privileged capture document.
                var field = typeof(VoiceVisionSource).GetField("_controller", BindingFlags.NonPublic | BindingFlags.Instance)!;
                while (!start.IsCompleted && field.GetValue(source) == null) await Task.Delay(40, token);
                if (start.IsCompleted) await start;
                dynamic browser = ((dynamic)field.GetValue(source)!).CoreWebView2;
                async Task<string> Evaluate(string script) => await browser.ExecuteScriptAsync(script);
                while (await Evaluate("typeof window.currentFrame === 'function'") != "true") await Task.Delay(40, token);
                Check(!start.IsCompleted && await source.SnapshotAsync(token) == null,
                    "No video before choosing a source");
                Check(await Evaluate("""
                    isSecureContext && !document.featurePolicy.allowsFeature('microphone') &&
                    document.featurePolicy.allowsFeature('display-capture') === screenMode &&
                    document.featurePolicy.allowsFeature('camera') === !screenMode
                    """) == "true", "The preview only permits the selected video source");
                Check(await Evaluate("""
                    !start.hidden && stop.textContent === cancelLabel && statusBadge.hidden &&
                    document.documentElement.scrollWidth <= innerWidth &&
                    document.documentElement.scrollHeight <= innerHeight
                    """) == "true", "Capture waits for a source and offers cancel without clipping");
                // Provide a local synthetic track without requesting camera, microphone or desktop access.
                await Evaluate("""
                    (() => {
                        const canvas = document.createElement('canvas');
                        canvas.width = 1920; canvas.height = 1080;
                        canvas.getContext('2d').fillRect(0, 0, 1920, 1080);
                        stream = canvas.captureStream(5);
                        video.srcObject = stream; video.hidden = false;
                        idle.hidden = start.hidden = true; setLive(true);
                        video.play().then(() => window.chrome.webview.postMessage('ready'));
                    })()
                    """);
                await start.WaitAsync(token);
                Check(await Evaluate("!statusBadge.hidden && stop.textContent === stopLabel") == "true",
                    "Sharing status and stop action appear after the source is ready");
                var jpeg = await Task.Run(() => source.SnapshotAsync(token), token);
                using var bitmap = new Bitmap(new MemoryStream(jpeg!));
                Check(jpeg is [255, 216, ..] && bitmap.PixelSize == new PixelSize(1280, 720),
                    "One scaled JPEG per speech turn");
                if (screen) await Evaluate("finish()");
                else owner.OwnedWindows.Single().Close();
                while (ended == 0) await Task.Delay(25, token);
                Check(ended == 1 && await source.SnapshotAsync(token) == null && !owner.OwnedWindows.Any(),
                    "Stopping video releases the source and prevents stale frames");
            }
        }
        finally { owner.Close(); }
    }
}
