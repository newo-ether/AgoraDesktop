using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class VoiceBarTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task VoiceBarAsync()
    {
        DraftAttachment photo = new("a", "file.png", "stage", "image", "ready");
        var snapshot = new VoiceSendDraft("owner", "draft", [photo]);
        Check(snapshot.Matches("owner", "draft", [photo]) && !snapshot.Matches("owner", "draft!", [photo]) &&
            !snapshot.Matches("owner", "draft", [photo, photo with { Id = "b" }]) &&
            !snapshot.Matches("owner", "draft", [photo with { StagedPath = "other" }]) &&
            !snapshot.Matches("owner", "draft", [photo with { Path = "other" }]) &&
            !snapshot.Matches("other", "draft", [photo]), "Dictation authorizes the clicked draft and selection only");
        var host = Find<VoiceMorphHost>("VoiceMorph");
        var composer = Find<Border>("ComposerCard");
        var strip = Find<ScrollViewer>("ComposerAttachmentScroll");
        var field = Find<Grid>("ComposerField");
        // The narrow fixture enters straight from the crash dialog during startup.
        // Capture the resting height, not an intermediate welcome animation frame.
        await UntilAsync(() => composer.Bounds.Height > 0 && composer.IsArrangeValid &&
            Find<Control>("Welcome").RenderTransform is Avalonia.Media.ScaleTransform { ScaleX: 1 } &&
            Find<Control>("Welcome").Opacity == 1, "voice starts from settled composer");
        var original = composer.Bounds;
        await RecordingHistoryAsync();
        var spectrum = Find<VoiceSpectrum>("VoiceCallSpectrum");
        var end = Find<Button>("VoiceCallEnd");
        var mute = Find<Button>("VoiceCallMute");
        var vision = Find<Button>("VoiceCallVision");
        var add = Find<Button>("VoiceCallAttach");
        host.SetCall(true, false, field, strip);
        window.CallBar.RenderCallControls(VoicePhase.Thinking);
        await UntilAsync(() => !composer.IsVisible && host.Bounds.Height <= 52, "Composer contracts into the call surface");
        Rect Bounds(Control item) => new(item.TranslatePoint(default, host)!.Value, item.Bounds.Size);
        var center = Bounds(spectrum);
        Check(center.Size == new Size(72, 26) && Math.Abs(center.Center.X - host.Bounds.Width / 2) < 1 &&
            Math.Abs(Bounds(vision).Left - Bounds(add).Right - 8) < 1 && Bounds(vision).Right < center.Left &&
            Math.Abs(Bounds(end).Left - Bounds(mute).Right - 8) < 1 && center.Right < Bounds(mute).Left &&
            Bounds(end).Right <= host.Bounds.Width && Bounds(add).Left >= 0, "Call spectrum and both button pairs have independent space");
        if (Environment.GetEnvironmentVariable("AGORA_VOICE_SCREEN_DIR") is { } path)
        {
            await Task.Delay(900);
            using var screenshot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
            screenshot.Render(window);
            screenshot.Save(Path.Combine(path, $"voice-{window.Width}.png"), PngBitmapEncoderOptions.Default);
        }
        window.CallBar.RenderCallControls(VoicePhase.Muted);
        host.SetCall(false, false, field, strip);
        await Task.Delay(60);
        host.SetCall(true, false, field, strip);
        await UntilAsync(() => !composer.IsVisible, "Reversing the transition retains the active call");
        host.SetCall(false, true, field, strip);
        await UntilAsync(() => composer.IsVisible && !end.IsEffectivelyVisible && strip.Parent == field &&
            Math.Abs(original.Height - composer.Bounds.Height) < 1, "Exiting restores the editor and original attachment strip");
    }

    internal async Task DevicesAsync(Agora.Execution.DesktopRuntime runtime)
    {
        var audio = Find<Button>("CallAudioButton");
        var create = Find<Button>("NewChatButton");
        var more = Find<Button>("MoreButton");
        bool MatchesIcon(string path) => audio.Content is MaterialIcon icon &&
            icon.Data?.Bounds == Avalonia.Media.StreamGeometry.Parse(path).Bounds;
        Rect Slot(Button button) => new(button.TranslatePoint(default, window)!.Value, button.Bounds.Size);
        var slot = Slot(create);
        var fixedMore = Slot(more);
        Check(!audio.IsVisible, "Idle title has no routing actions");
        var profile = new Agora.Execution.VoiceProfile("test", "test", "SYSTEM");
        var call = new VoiceCall(profile, profile, runtime.ReadVoiceCall(), runtime,
            new VoiceFillerAudio(runtime.Paths.Root, new SettingsWrites()), (_, _, _) => { }, CancellationToken.None);
        window.CallBar.Present(call, false);
        try
        {
            await UntilAsync(() => audio.IsEffectivelyVisible && audio.Bounds.Width > 0, "Call audio controls appear");
            await UntilAsync(() => !create.IsVisible && audio.Opacity == 1, "New chat crossfade completes");
            await UntilAsync(() => MatchesIcon(VoiceIcons.HeadsetMic),
                "System default resolves the active headset even without a descriptive label");
            Check(Slot(audio) == slot && Slot(more) == fixedMore && !create.IsHitTestVisible,
                "Routing replaces just New Chat without moving More");
            foreach (bool output in new[] { true, false })
            {
                Click("CallAudioButton");
                var menu = await MenuAsync("Call device list opens");
                var labels = menu.Items.SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>()).Select(t => t.Text);
                Check(labels.SequenceEqual(new[] { true, false }.SelectMany(direction =>
                    new[] { UiText.Get("System Default") }.Concat(new FixtureDevices().List(direction).Select(d => d.Name)))) &&
                    menu.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name?.EndsWith("DeviceHeader") == true)
                        .Select(t => t.Text).SequenceEqual(new[] { VoiceDevices.Title(true), VoiceDevices.Title(false) }),
                    "Checked speaker and microphone sections in one menu");
                if (Environment.GetEnvironmentVariable("AGORA_VOICE_SCREEN_DIR") is { } dir)
                {
                    await Task.Delay(420);
                    using var shot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
                    shot.Render(window);
                    shot.Save(Path.Combine(dir, $"routes-{window.Width}{(output ? "-default" : "")}.png"), PngBitmapEncoderOptions.Default);
                }
                ClickMenuItem(menu, output ? "VoiceOutputDevice1" : "VoiceInputDevice0");
                await UntilAsync(() => !menu.IsLoaded, "Routing menu closes");
                if (output)
                {
                    Check(runtime.ReadVoice(true).OutputDevice == "out-a", "Call speaker persists to settings");
                    await UntilAsync(() => MatchesIcon(VoiceIcons.VolumeUp), "Explicit output changes the call icon");
                }
            }
        }
        finally
        {
            window.CallBar.Present(null, false);
            call.End();
            runtime.Settings.Voice.OutputDevice.TrySet("out-a", "auto");
        }
        await UntilAsync(() => create.IsVisible && Slot(create) == slot && !audio.IsVisible && Find<Border>("ComposerCard").IsVisible, "Call exit hides routing");
    }

    private async Task RecordingHistoryAsync()
    {
        var capsule = Find<ComposerCapsuleHost>("VoiceCapsule");
        var history = capsule.GetVisualDescendants().OfType<ComposerLevelHistory>().Single();
        var recorder = history.Recorder!;
        void CheckTrace(bool full, bool empty = false)
        {
            using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(capsule.Bounds.Size, 1));
            bitmap.Render(capsule);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            using var pixels = SkiaSharp.SKBitmap.Decode(stream.ToArray());
            var origin = history.TranslatePoint(default, capsule)!.Value;
            int left = (int)origin.X, right = (int)(origin.X + history.Bounds.Width);
            int top = (int)origin.Y;
            var background = pixels.GetPixel(left + 2, top);
            bool Ink(int x, int dy) => pixels.GetPixel(x, top + dy) != background;
            if (empty)
            {
                Check(!Enumerable.Range(left, right - left).Any(x => Ink(x, 6) || Ink(x, 12)),
                    "Delayed device startup does not reveal a previous waveform");
                return;
            }
            Check(Enumerable.Range(right - 40, 35).Count(x => Ink(x, 6)) >= 4,
                "Recording bars paint after delayed startup");
            int blocks = (right - left - 20) / 20;
            if (full)
                Check(blocks > 0 && Enumerable.Range(0, blocks).All(block =>
                    Enumerable.Range(left + 10 + block * 20, 20).Any(i => Ink(i, 6))),
                    $"Meter spans {right - left}px with actual recorded levels");
            else
                Check(!Enumerable.Range(left, Math.Max(1, right - left - recorder.Snapshot().Total * 5 - 5))
                    .Any(x => Ink(x, 12)), "No baseline before capture");
        }
        var glyph = Find<MaterialIcon>("VoiceAttachGlyph");
        var position = glyph.TranslatePoint(default, capsule);
        window.VoiceInput.SetCapsuleTarget(1);
        try
        {
            await UntilAsync(() => capsule.Progress == 1 && history.IsEffectivelyVisible &&
                history.Bounds.Width > 40, "recording controls settle before device startup");
            Check(glyph.Opacity == 1 && glyph.TranslatePoint(default, capsule) != null &&
                glyph.Bounds.Center.X == 24 && position != null &&
                glyph.RenderTransform is Avalonia.Media.RotateTransform { Angle: -45 },
                "The same attachment glyph rotates into cancel at the fixed control center");
            recorder.Start();
            recorder.AddPeak(.95);
            await UntilAsync(() => recorder.Snapshot().Total > 0, "First sample published");
            var rightAnchor = history.Bounds.Right;
            var distances = new List<int>();
            for (int frame = 0; frame < 9; frame++)
            {
                using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(capsule.Bounds.Size, 1));
                bitmap.Render(capsule);
                using var stream = new MemoryStream();
                bitmap.Save(stream, PngBitmapEncoderOptions.Default);
                using var pixels = SkiaSharp.SKBitmap.Decode(stream.ToArray());
                var origin = history.TranslatePoint(default, capsule)!.Value;
                int left = (int)origin.X, right = (int)(origin.X + history.Bounds.Width);
                int y = (int)origin.Y + 5;
                var signal = Enumerable.Range(left, right - left).Where(x => pixels.GetPixel(x, y) != pixels.GetPixel(left, y)).ToArray();
                Check(signal.Length > 0 && signal.Length <= 5, "One isolated pulse in rendered history");
                distances.Add(right - signal.Max());
                Console.WriteLine($"Wave {window.Width} frame {frame} t={System.Diagnostics.Stopwatch.GetElapsedTime(recorder.StartedAt).TotalMilliseconds:F0}ms width={right-left} gap={distances.Last()}");
                if (Environment.GetEnvironmentVariable("AGORA_VOICE_SCREEN_DIR") is { } path)
                    bitmap.Save(Path.Combine(path, $"wave-{window.Width}-{frame}.png"), PngBitmapEncoderOptions.Default);
                await Task.Delay(25);
            }
            Check(distances.First() <= 6 && distances.Last() > distances.First() + 8 &&
                distances.SequenceEqual(distances.Order()) && distances.Distinct().Count() >= 4,
                "Pulse enters on right and slides continuously left between sample ticks");
            for (int i = 0; i < 12; i++)
            {
                recorder.AddPeak(.85);
                await Task.Delay(65);
            }
            Check(history.Bounds.Right == rightAnchor, "Timer second rollover keeps the right anchor");
            CheckTrace(false);
            var host = Find<ChatComposer>("ComposerHost");
            double width = history.Bounds.Width;
            if (width > 480)
            {
                double maximum = host.MaxWidth;
                host.MaxWidth = 480;
                try
                {
                    await UntilAsync(() => history.Bounds.Width < width && history.IsArrangeValid, "Live meter shrinks");
                    CheckTrace(false);
                    void Peak() => recorder.AddPeak(.85);
                    recorder.Advanced += Peak;
                    try { await Task.Delay(TimeSpan.FromMilliseconds((width / 5 + 6) * SpeechLevelRecorder.TickMilliseconds)); }
                    finally { recorder.Advanced -= Peak; }
                }
                finally { host.MaxWidth = maximum; }
                await UntilAsync(() => history.Bounds.Width == width && history.IsArrangeValid, "Live meter expands");
                CheckTrace(true);
            }
            recorder.Stop();
            history.Transcribing = true;
            await Task.Delay(100);
            Check(recorder.Snapshot().Samples.Length > 0, "Transcription keeps the stopped levels");
            history.Transcribing = false;
            window.VoiceInput.SetCapsuleTarget(0);
            window.VoiceInput.SetCapsuleTarget(1);
            Check(recorder.Snapshot().Samples.Length == 0 && recorder.StartedAt == 0,
                "A rapid second recording clears history before the new driver starts");
            CheckTrace(false, empty: true);
            recorder.Start();
            recorder.AddPeak(.85);
            await UntilAsync(() => recorder.Snapshot().Total >= 2, "Fresh levels advance");
            recorder.Stop();
        }
        finally
        {
            window.VoiceInput.SetCapsuleTarget(0);
        }
        await UntilAsync(() => capsule.Progress == 0 && !history.IsEffectivelyVisible, "recording capsule closed");
        Check(recorder.Snapshot().Samples.Length == 0, "Normal collapse releases the previous trace");
    }
}
