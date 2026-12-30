using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Agora.Execution;
using Avalonia.Media.Imaging;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class VoiceVisionTests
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
                if (OperatingSystem.IsLinux())
                {
                    await CheckLinuxVisionAsync(owner, screen, token);
                    continue;
                }
                using var source = new WindowsVoiceVision();
                int ended = 0;
                source.Ended += () => ended++;
                var start = source.StartAsync(owner, screen, token);
                // Reach the private controller only in this test. The application exposes no
                // arbitrary script entry point into the privileged capture document.
                var field = typeof(WindowsVoiceVision).GetField("_controller", BindingFlags.NonPublic | BindingFlags.Instance)!;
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

    private static async Task CheckLinuxVisionAsync(Window owner, bool screen, CancellationToken token)
    {
        // The callback substitutes only the input device. No desktop or camera permission is requested.
        int opened = 0, ended = 0;
        using var source = new LinuxVoiceVision(() =>
        {
            opened++;
            return DesktopMediaPlayer.Start("ffmpeg", ["-nostdin", "-loglevel", "error", "-re", "-f", "lavfi",
                "-i", "testsrc2=size=1280x720:rate=5", "-c:v", "mjpeg", "-f", "image2pipe", "pipe:1"]);
        });
        source.Ended += () => ended++;
        var task = source.StartAsync(owner, screen, token);
        var dialog = owner.OwnedWindows.Single();
        Button ButtonNamed(string name) => dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        void Click(string name) => ButtonNamed(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(150, token);
        Check(opened == 0 && !task.IsCompleted && await source.SnapshotAsync(token) == null,
            "No device or video before explicit Linux capture consent");
        Click("StartCapture");
        await task.WaitAsync(token);
        var jpeg = await Task.Run(() => source.SnapshotAsync(token), token);
        using var bitmap = new Bitmap(new MemoryStream(jpeg!));
        Check(opened == 1 && jpeg is [255, 216, ..] && bitmap.PixelSize == new PixelSize(1280, 720) &&
            ButtonNamed("StopCapture").IsVisible, "Linux vision has a live preview, JPEG and a stop action");
        if (screen) Click("StopCapture");
        else dialog.Close();
        await Task.Delay(100, token);
        Check(ended == 1 && await source.SnapshotAsync(token) == null && !owner.OwnedWindows.Any(),
            "Linux camera and display capture reject stale frames after stop");
        if (!screen || Environment.GetEnvironmentVariable("AGORA_TEST_AUDIO") != "fixture") return;
        var audio = DesktopPlatform.Current.Audio;
        Check(audio.InstalledVoices().Length > 0, "Local speech synthesis voices are available");
        var wave = await audio.SynthesizeAsync(new VoiceProfile("test", "test", "SYSTEM", Language: "en"),
            "test", token);
        int starts = 0;
        await CallAudio.PlayAsync(wave, token, playing: () => starts++);
        Check(starts == 1, "Local synthesized WAV plays through the test device");
        int frames = 0;
        await audio.CaptureAsync("auto", (bytes, epoch) => { frames++; return frames < 4; },
            token, () => 1, () => starts++);
        Check(starts == 2 && frames == 4, "Local input starts once and releases the test device");
    }
}
