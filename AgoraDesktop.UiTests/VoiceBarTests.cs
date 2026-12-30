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

    private async Task RecordingHistoryAsync()
    {
        var capsule = Find<ComposerCapsuleHost>("VoiceCapsule");
        var history = capsule.GetVisualDescendants().OfType<ComposerLevelHistory>().Single();
        var recorder = history.Recorder!;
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
            for (int i = 0; i < 12; i++)
            {
                recorder.AddPeak(.85);
                await Task.Delay(65);
            }
            using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(capsule.Bounds.Size, 1));
            bitmap.Render(capsule);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            using var pixels = SkiaSharp.SKBitmap.Decode(stream.ToArray());
            var origin = history.TranslatePoint(default, capsule)!.Value;
            int y = (int)origin.Y + 6;
            int right = (int)(origin.X + history.Bounds.Width);
            var background = pixels.GetPixel((int)origin.X + 2, y);
            Check(Enumerable.Range(right - 40, 35).Count(x => pixels.GetPixel(x, y) != background) >= 4,
                "recording bars actually paint above the capsule after delayed startup");
        }
        finally
        {
            recorder.Reset();
            window.VoiceInput.SetCapsuleTarget(0);
        }
        await UntilAsync(() => capsule.Progress == 0 && !history.IsEffectivelyVisible, "recording capsule closed");
    }
}
