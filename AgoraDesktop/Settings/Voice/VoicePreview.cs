using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class VoicePreview(IVoiceProfiles profiles, ISpeechService speech, ISettingsSurface surface)
{
    private CancellationTokenSource? active;
    public void Stop() => active?.Cancel();

    public Button Row(DesktopSettingsPage page, bool output, Func<VoiceProfile?> read, Func<string?> key,
        Func<ISpeechService?>? reuse = null)
    {
        string title = Get(output ? "Test Text to Speech" : "Test Speech to Text");
        string subtitle = Get(output ? "Play a short sample with the selected voice" : "Record a short clip to verify transcription");
        bool available = read() != null;
        var control = SettingsControls.Glyph(RoundedIcons.PlayArrow);
        control.Bind(MaterialIcon.ForegroundProperty, control.GetResourceObservable("Primary"));
        var row = DesktopSettingsPage.Row("VoiceTest", title, available ? subtitle : Get(output ? "Add a synthesizer first" : "Add a recognizer first"),
            output ? VoiceIcons.RecordVoiceOver : VoiceIcons.Mic, () => { }, control);
        var labels = (StackPanel)((Grid)row.Content!).Children[1];
        var heading = (TextBlock)labels.Children[0];
        var summary = (TextBlock)labels.Children[1];
        row.Focusable = row.IsHitTestVisible = available;
        if (!available) row.Opacity = .38;
        CancellationTokenSource? current = null;
        TaskCompletionSource? finish = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var clock = new Stopwatch();
        timer.Tick += (_, _) => heading.Text = Get("Recording") + " · " + clock.Elapsed.ToString(@"mm\:ss");
        row.DetachedFromVisualTree += (_, _) => { timer.Stop(); current?.Cancel(); };
        row.Click += async (_, _) =>
        {
            if (!row.IsLoaded || !surface.IsCurrent(page)) return;
            if (current != null)
            {
                if (finish != null) finish.TrySetResult(); else current.Cancel();
                return;
            }
            if (read() is not { } profile) return;
            var previewKey = key();
            var session = reuse?.Invoke() ?? speech;
            active?.Cancel();
            using var source = current = active = new CancellationTokenSource();
            var token = source.Token;
            async Task<T> PreviewAsync<T>(Func<Task<T>> run)
            {
                if (!profile.Cloud) return await run();
                // A synchronous platform keyring can outlive the page. Keep
                // the operation joined to the same window shutdown barrier.
                T result = default!;
                await surface.Writes.RunAsync(async () => result = await Task.Run(run, token));
                return result;
            }
            try
            {
                control.Data = StreamGeometry.Parse(VoiceIcons.Stop);
                if (output)
                {
                    heading.Text = Get("Synthesizing…");
                    summary.Text = Get("Tap to stop playback");
                    string sample = profile.PrimaryLanguage switch
                    {
                        "zh" => "你好，这是 Agora 语音朗读测试。当前语音合成器已就绪，可以流畅朗读回复内容。",
                        "en" => "Hello from Agora. Your text-to-speech voice is ready to read replies aloud.",
                        _ => Get("Hello from Agora. Your text-to-speech voice is ready to read replies aloud.")
                    };
                    var audio = await PreviewAsync(() => CallAudio.SynthesizeAsync(session, profile, sample, token, previewKey));
                    token.ThrowIfCancellationRequested();
                    heading.Text = Get("Playing sample");
                    await CallAudio.PlayAsync(audio, token, device: profiles.ReadVoice(true).OutputDevice);
                    summary.Text = subtitle;
                }
                else
                {
                    var stopped = finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    heading.Text = Get("Recording") + " · 00:00";
                    summary.Text = Get("Tap to stop and transcribe");
                    clock.Restart(); timer.Start();
                    using var pcm = new MemoryStream();
                    await CallAudio.CaptureAsync(profiles.ReadVoice(false).InputDevice, frame =>
                    {
                        pcm.Write(frame);
                        return !stopped.Task.IsCompleted && pcm.Length < VoiceAudio.Rate * 2 * profile.MaxSeconds;
                    }, token);
                    token.ThrowIfCancellationRequested();
                    timer.Stop(); finish = null;
                    heading.Text = Get("Transcribing…");
                    summary.Text = Get("Processing captured audio");
                    var wave = VoiceAudio.Wave(pcm.ToArray());
                    var result = await PreviewAsync(() => CallAudio.RecognizeAsync(session, profile, wave, token, previewKey));
                    token.ThrowIfCancellationRequested();
                    summary.Text = result.Length == 0 ? Get("No speech recognized") : Get("Result: %1$s").Replace("%1$s", result);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { summary.Text = subtitle; }
            catch (Exception) { summary.Text = Get(output ? "Unable to play speech" : "Unable to record audio"); }
            finally
            {
                timer.Stop(); finish = null; current = null;
                if (active == source) active = null;
                heading.Text = title;
                control.Data = StreamGeometry.Parse(RoundedIcons.PlayArrow);
            }
        };
        return row;
    }
}
