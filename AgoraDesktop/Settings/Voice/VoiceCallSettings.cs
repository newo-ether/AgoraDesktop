using System;
using System.Collections.Generic;
using Agora.Storage;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;
using static AgoraDesktop.VoiceFields;

namespace AgoraDesktop;

internal sealed class VoiceCallSettings(IVoiceProfiles profiles, ISpeechService speech, IVoiceSettingsHost surface,
    VoiceFillerAudio filler, VoiceControlPreferences preferences, VoiceDevices? devices)
{
    private CancellationTokenSource? active;
    public void Stop() => active?.Cancel();

    public void Open(Action<bool> openEngine)
    {
        var page = surface.VoiceSection("call", "Voice Chat", surface.VoiceOverview);
        void Render()
        {
            if (!surface.IsCurrent(page)) return;
            var stt = profiles.ReadVoice(false);
            var tts = profiles.ReadVoice(true);
            page.Body.Children.Clear();
            var missing = new List<Control>();
            foreach (var output in new[] { false, true })
            {
                if ((output ? tts : stt).Usable) continue;
                missing.Add(Page.Row(output ? "VoiceNeedsTts" : "VoiceNeedsStt", Get(VoiceSettings.VoiceTitle(output)),
                    Get("Off or not configured. Tap to set up"), output ? VoiceIcons.VolumeUp : VoiceIcons.Mic,
                    () => { if (surface.IsCurrent(page)) openEngine(output); }, SettingsControls.Glyph(VoiceIcons.ChevronRight, 24)));
            }
            if (missing.Count != 0) page.Body.Children.Add(Page.Group("Required", missing.ToArray()));
            if (devices != null)
                page.Body.Children.Add(Page.Group("Audio Devices", devices.Row(false, surface, page, Render),
                    devices.Row(true, surface, page, Render)));
            var settings = profiles.ReadVoiceCall();
            void Save(Action write, bool redraw)
            {
                if (!surface.IsCurrent(page)) return;
                try { write(); surface.VoiceChanged(); }
                catch (Exception error) { surface.Notice(error.Message); redraw = true; }
                if (redraw) Render();
            }
            Button Dropdown(string key, SettingValue<string> field, string label, string summary, string icon,
                string selected, params (string, string)[] values) =>
                VoiceDropdown(surface, page, key, label, summary, icon, selected, values,
                    value => Save(() => field.Save(selected, value), true));
            int delay = settings.DelayMs;
            var rows = new List<Control>
            {
                SettingsChanges.Switch("VoiceInterrupt", "Interrupt by Speaking", "Talk over the assistant to stop it reading aloud. The reply keeps generating until you send",
                    VoiceIcons.WavingHand, preferences.BargeIn, surface, page, surface.VoiceChanged),
                Dropdown("voiceCallBargeInSensitivity", preferences.Sensitivity, "Interruption Sensitivity", "Higher reacts to quieter speech but may pick up speaker echo",
                    VoiceIcons.Hearing, settings.Sensitivity, ("LOW", "Low"), ("MEDIUM", "Medium"), ("HIGH", "High")),
                Dropdown("voiceCallEndOfTurnDelay", preferences.EndOfTurn, "Pause Before Reply", "How long you can pause before your turn ends. Applies to the next call",
                    RoundedIcons.Timer, settings.EndOfTurn, ("FAST", "Short"), ("BALANCED", "Standard"), ("PATIENT", "Long")),
                Dropdown("voiceCallThinkingSound", preferences.ThinkingSound, "Waiting Sound", "What plays while the reply is being prepared",
                    VoiceIcons.MusicNote, settings.ThinkingSound, ("OFF", "Silent"), ("CHIME", "Soft tone"), ("SENTENCE", "Short spoken line"))
            };
            if (settings.ThinkingSound != "OFF")
                rows.Add(new DesktopSettingsSlider("VoiceWaitMs", "Wait Before It Plays", "Applies to both the soft tone and the spoken line",
                    RoundedIcons.Timer, 2, 20, settings.DelayMs / 100d, true, surface.ReducedMotion,
                    n => Get("%1$d ms").Replace("%1$d", ((int)Math.Round(n) * 100).ToString()),
                    value => Save(() => preferences.DelayMs.Save(ref delay, (int)Math.Round(value) * 100), false)));
            if (settings.ThinkingSound == "SENTENCE")
            {
                rows.Add(Dropdown("voiceCallThinkingSoundLanguage", preferences.Language, "Spoken Line Language",
                    "Language of the short spoken line. A language without lines plays the English ones", RoundedIcons.Language,
                    settings.Language, ("AUTO", "Follow System"), ("CHINESE", "简体中文"), ("ENGLISH", "English")));
                if (tts.Active is { Cloud: true } profile)
                    rows.Add(VoiceFillerRow(page, profile, VoiceFillerAudio.Lines(settings, stt.Active), Render));
            }
            page.Body.Children.Add(Page.Group("Conversation", rows.ToArray()));
        }
        Render();
    }

    private Button VoiceFillerRow(Page page, VoiceProfile profile, string[] lines, Action redraw)
    {
        var cached = lines.Count(line => File.Exists(filler.PathFor(profile, line)));
        bool ready = cached == lines.Length;
        var hint = (ready ? Get("All %1$d lines cached. Tap to preview one")
            : cached == 0 ? Get("Tap to generate %1$d short lines for instant playback") : Get("%1$d of %2$d lines cached. Tap to finish generating"))
            .Replace("%1$d", (cached == 0 ? lines.Length : cached).ToString()).Replace("%2$d", lines.Length.ToString());
        CancellationTokenSource? operation = null;
        Button item = null!;
        var play = ready ? SettingsControls.Action(RoundedIcons.PlayArrow, Get("Preview")) : MaterialControls.DialogAction("Generate");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { play } };
        if (ready)
        {
            var refresh = SettingsControls.Action(RoundedIcons.Refresh, Get("Regenerate"));
            refresh.Click += async (_, e) => { e.Handled = true; await Run(true); };
            actions.Children.Add(refresh);
        }
        play.Click += async (_, e) => { e.Handled = true; await Run(false); };
        item = Page.Row("VoiceFiller", Get("Filler Audio"), hint, VoiceIcons.VolumeUp, async () => await Run(false), actions);
        item.DetachedFromVisualTree += (_, _) => operation?.Cancel();
        async Task Run(bool regenerate)
        {
            if (operation is not null || !item.IsLoaded || !surface.IsCurrent(page)) return;
            Stop();
            using var source = active = operation = new CancellationTokenSource();
            try
            {
                if (ready && !regenerate)
                {
                    var line = filler.Next(lines);
                    var wave = await File.ReadAllBytesAsync(filler.PathFor(profile, line), source.Token);
                    await CallAudio.PlayAsync(wave, source.Token, device: preferences.OutputDevice.Read());
                    return;
                }
                var description = (TextBlock)((StackPanel)((Grid)item.Content!).Children[1]).Children[1];
                for (int i = 0; i < lines.Length; i++)
                {
                    string path = filler.PathFor(profile, lines[i]);
                    if (!regenerate && File.Exists(path)) continue;
                    description.Text = Get("Generating %1$d/%2$d").Replace("%1$d", (i + 1).ToString()).Replace("%2$d", lines.Length.ToString());
                    var audio = await CallAudio.SynthesizeAsync(speech, profile, lines[i], source.Token);
                    source.Token.ThrowIfCancellationRequested();
                    if (!surface.IsCurrent(page)) return;
                    await filler.PublishAsync(path, audio, () => surface.IsCurrent(page), source.Token);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception) { if (surface.IsCurrent(page)) surface.Notice(Get("Unable to play speech")); }
            finally
            {
                operation = null;
                if (active == source) active = null;
                if (!source.IsCancellationRequested && surface.IsCurrent(page)) redraw();
            }
        }
        return item;
    }
}
