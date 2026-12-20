using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private async Task VoiceBarAsync()
    {
        var snapshot = new MainWindow.VoiceSendDraft("owner", "draft", ["a"]);
        DraftAttachment photo = new("a", "file.png", "", null, "ready");
        Check(snapshot.Matches("owner", "draft", [photo]) && !snapshot.Matches("owner", "draft!", [photo]) &&
            !snapshot.Matches("owner", "draft", [photo, photo with { Id = "b" }]) &&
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
        var spectrum = Find<VoiceSpectrum>("VoiceCallSpectrum");
        var end = Find<Button>("VoiceCallEnd");
        var mute = Find<Button>("VoiceCallMute");
        var vision = Find<Button>("VoiceCallVision");
        var add = Find<Button>("VoiceCallAttach");
        host.SetCall(true, false, field, strip);
        window.RenderCallControls(VoicePhase.Thinking);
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
        window.RenderCallControls(VoicePhase.Muted);
        host.SetCall(false, false, field, strip);
        await Task.Delay(60);
        host.SetCall(true, false, field, strip);
        await UntilAsync(() => !composer.IsVisible, "Reversing the transition retains the active call");
        host.SetCall(false, true, field, strip);
        await UntilAsync(() => composer.IsVisible && !end.IsEffectivelyVisible && strip.Parent == field &&
            Math.Abs(original.Height - composer.Bounds.Height) < 1, "Exiting restores the editor and original attachment strip");
    }
}
