using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace AgoraDesktop;

public partial class MainWindow
{
    private void OpenVoiceCallSettings(bool forward = true)
    {
        var page = VoiceSection("call", "Voice Chat", VoiceOverview, forward);
        void Render()
        {
            if (_settingsPage != page) return;
            var stt = _runtime.ReadVoice(false);
            var tts = _runtime.ReadVoice(true);
            page.Body.Children.Clear();
            var missing = new List<Control>();
            foreach (var output in new[] { false, true })
            {
                if ((output ? tts : stt).Usable) continue;
                missing.Add(Page.Row(output ? "VoiceNeedsTts" : "VoiceNeedsStt", Get(VoiceTitle(output)),
                    Get("Off or not configured. Tap to set up"), output ? VoiceIcons.VolumeUp : VoiceIcons.Mic,
                    () => OpenVoiceEngines(output, true), ChatIcon(VoiceIcons.ChevronRight, 24)));
            }
            if (missing.Count != 0) page.Body.Children.Add(Page.Group("Required", missing.ToArray()));
            var settings = _runtime.ReadVoiceCall();
            Button Dropdown(string key, string label, string summary, string icon, string selected, params (string, string)[] values) =>
                VoiceDropdown(key, label, summary, icon, selected, values, value => SaveVoiceSetting(key, value, Render));
            var rows = new List<Control>
            {
                Page.Switch("VoiceInterrupt", "Interrupt by Speaking", "Talk over the assistant to stop it reading aloud. The reply keeps generating until you send",
                    VoiceIcons.WavingHand, () => _runtime.ReadVoiceCall().BargeIn,
                    () => SaveVoiceSetting("voiceCallBargeInEnabled", !_runtime.ReadVoiceCall().BargeIn)),
                Dropdown("voiceCallBargeInSensitivity", "Interruption Sensitivity", "Higher reacts to quieter speech but may pick up speaker echo",
                    VoiceIcons.Hearing, settings.Sensitivity, ("LOW", "Low"), ("MEDIUM", "Medium"), ("HIGH", "High")),
                Dropdown("voiceCallEndOfTurnDelay", "Pause Before Reply", "How long you can pause before your turn ends. Applies to the next call",
                    RoundedIcons.Timer, settings.EndOfTurn, ("FAST", "Short"), ("BALANCED", "Standard"), ("PATIENT", "Long")),
                Dropdown("voiceCallThinkingSound", "Waiting Sound", "What plays while the reply is being prepared",
                    VoiceIcons.MusicNote, settings.ThinkingSound, ("OFF", "Silent"), ("CHIME", "Soft tone"), ("SENTENCE", "Short spoken line"))
            };
            if (settings.ThinkingSound != "OFF")
                rows.Add(new DesktopSettingsSlider("VoiceWaitMs", "Wait Before It Plays", "Applies to both the soft tone and the spoken line",
                    RoundedIcons.Timer, 2, 20, settings.DelayMs / 100d, true, ReducedMotion,
                    n => Get("%1$d ms").Replace("%1$d", ((int)Math.Round(n) * 100).ToString()),
                    value => SaveVoiceSetting("voiceCallThinkingSoundDelayMs", (int)Math.Round(value) * 100)));
            if (settings.ThinkingSound == "SENTENCE")
            {
                rows.Add(Dropdown("voiceCallThinkingSoundLanguage", "Spoken Line Language",
                    "Language of the short spoken line. A language without lines plays the English ones", RoundedIcons.Language,
                    settings.Language, ("AUTO", "Follow System"), ("CHINESE", "简体中文"), ("ENGLISH", "English")));
                if (tts.Active is { Cloud: true } profile)
                    rows.Add(VoiceFillerRow(profile, FillerLines(settings, stt.Active), Render));
            }
            page.Body.Children.Add(Page.Group("Conversation", rows.ToArray()));
        }
        Render();
    }

    private int _nextFiller;
    private string[] FillerLines(VoiceCallPreferences settings, VoiceProfile? recognizer)
    {
        var language = recognizer?.PrimaryLanguage;
        if (string.IsNullOrEmpty(language)) language = Selection == "system" ? CultureInfo.CurrentUICulture.Name : Selection;
        bool chinese = settings.Language == "CHINESE" || (settings.Language == "AUTO" &&
            (language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) || language == "yue"));
        return chinese
            ? ["嗯，我看看", "好的，稍等", "这个我理一理", "让我想一下，马上说", "我查一下，稍等片刻", "我先确认一下，很快就好",
                "稍等，我把这个捋一捋", "让我整理一下思路，再跟你说"]
            : ["Let me see", "One moment", "Let me think", "I will take a look", "Hold on, let me check",
                "Let me put this together", "Give me a second to think it through", "Let me work through that and get back to you"];
    }

    private string VoiceFillerPath(VoiceProfile voice, string line)
    {
        var signature = JsonSerializer.Serialize(new { voice.Id, voice.Protocol, voice.BaseUrl, voice.Model, voice.Speed, voice.Voice, voice.Language, line });
        return Path.Combine(_runtime.Paths.Root, "latency_filler", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))) + ".wav");
    }

    private Button VoiceFillerRow(VoiceProfile profile, string[] lines, Action redraw)
    {
        var cached = lines.Count(line => File.Exists(VoiceFillerPath(profile, line)));
        bool ready = cached == lines.Length;
        var hint = (ready ? Get("All %1$d lines cached. Tap to preview one")
            : cached == 0 ? Get("Tap to generate %1$d short lines for instant playback") : Get("%1$d of %2$d lines cached. Tap to finish generating"))
            .Replace("%1$d", (cached == 0 ? lines.Length : cached).ToString()).Replace("%2$d", lines.Length.ToString());
        CancellationTokenSource? operation = null;
        Button item = null!;
        var play = ready ? SettingsControls.Action(RoundedIcons.PlayArrow, Get("Preview")) : PageDialogAction("Generate");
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
            if (operation is not null) return;
            using var source = operation = new CancellationTokenSource();
            try
            {
                if (ready && !regenerate)
                {
                    var line = lines[_nextFiller++ % lines.Length];
                    var wave = await File.ReadAllBytesAsync(VoiceFillerPath(profile, line), source.Token);
                    await WindowsVoiceAudio.PlayAsync(wave, source.Token);
                    return;
                }
                var description = (TextBlock)((StackPanel)((Grid)item.Content!).Children[1]).Children[1];
                for (int i = 0; i < lines.Length; i++)
                {
                    string path = VoiceFillerPath(profile, lines[i]);
                    if (!regenerate && File.Exists(path)) continue;
                    description.Text = Get("Generating %1$d/%2$d").Replace("%1$d", (i + 1).ToString()).Replace("%2$d", lines.Length.ToString());
                    var audio = await WindowsVoiceAudio.SynthesizeAsync(_runtime, profile, lines[i], source.Token);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temporary, audio, source.Token);
                        File.Move(temporary, path, true);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception) { Notice(Get("Unable to play speech")); }
            finally { operation = null; if (!source.IsCancellationRequested) redraw(); }
        }
        return item;
    }
}
