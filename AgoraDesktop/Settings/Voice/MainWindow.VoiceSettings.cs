using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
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
    private static string VoiceTitle(bool output) => output ? "Text to Speech" : "Speech to Text";

    private void RenderVoiceSettings(Page page)
    {
        var recognition = _runtime.ReadVoice(false);
        var synthesis = _runtime.ReadVoice(true);
        bool ready = recognition.Usable && synthesis.Usable;
        Button Entry(string id, string label, string subtitle, string icon, bool enabled, Action open)
        {
            var item = Page.Row(id, Get(label), subtitle, icon, open);
            if (!enabled) ((Grid)item.Content!).Children[0].Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("EmptyIconInk"));
            return item;
        }
        string Status(VoicePreferences state) => !state.Enabled ? Get("Off") : state.Active is { } profile
            ? Get("On · %1$s").Replace("%1$s", profile.Name) : Get("On · Not configured");
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Voice",
            Entry("VoiceInput", VoiceTitle(false), Status(recognition), VoiceIcons.Mic, recognition.Enabled, () => OpenVoiceEngines(false)),
            Entry("VoiceOutput", VoiceTitle(true), Status(synthesis), VoiceIcons.VolumeUp, synthesis.Enabled, () => OpenVoiceEngines(true)),
            Entry("VoiceCall", "Voice Chat", Get(ready ? "Interruptions, turn timing, and sounds" : "Requires Speech to Text and Text to Speech"),
                SettingsSymbols.Voice, ready, () => OpenVoiceCallSettings())));
    }

    private void VoiceOverview()
    {
        if (_settingsNavigation is null) return;
        _settingsDestination = "voice";
        _settingsPage = new Page(Get("Voice"), BackFromSettingsCategory, () => ReducedMotion)
            { TwoPane = _settingsShell?.IsWide == true, ScrollKey = "voice" };
        RenderVoiceSettings(_settingsPage);
        _settingsNavigation.Navigate(_settingsPage, false, RestoreSettingsFocus);
    }

    private Page VoiceSection(string key, string title, Action back, bool forward)
    {
        _settingsDestination = "voice-" + key;
        _settingsPage = new Page(Get(title), back, () => ReducedMotion) { ScrollKey = _settingsDestination };
        _settingsNavigation!.Navigate(_settingsPage, forward, RestoreSettingsFocus);
        return _settingsPage;
    }

    private Button VoiceDropdown(string id, string title, string description, string icon, string selected,
        (string Id, string Label)[] choices, Action<string> apply)
    {
        string current = choices.FirstOrDefault(item => item.Id == selected).Label ?? selected;
        var value = new TextBlock { Text = Get(current), FontSize = 13, LineHeight = 18, FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        value.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
        Button row = null!;
        row = Page.Row(id, Get(title), Get(description), icon,
            () => OpenMessageMenu(row, choices.Select((item, index) => new WebMenuItem(id + index, Get(item.Label), "",
                () => apply(item.Id), Selected: selected == item.Id)).ToArray()), value);
        return row;
    }

    private void SaveVoiceSetting(string key, JsonNode value, Action? redraw = null)
    {
        try
        {
            _runtime.Settings.Update(root => root[key] = value);
            RefreshVoiceControls();
            redraw?.Invoke();
        }
        catch (Exception error) { Notice(error.Message); }
    }

    private void OpenVoiceEngines(bool output, bool fromCall = false, bool forward = true)
    {
        var page = VoiceSection(output ? "tts" : "stt", VoiceTitle(output), () =>
        {
            if (fromCall) OpenVoiceCallSettings(false); else VoiceOverview();
        }, forward);
        string key = output ? "textToSpeechEnabled" : "speechRecognitionEnabled";
        string label = output ? "Read Aloud" : "Voice Input";
        string subtitle = output ? "Show a speaker button below assistant messages" : "Show a microphone button next to Send";
        var enable = Page.Switch("VoiceEnable", label, subtitle, output ? VoiceIcons.VolumeUp : VoiceIcons.Mic,
            () => _runtime.ReadVoice(output).Enabled,
            () => SaveVoiceSetting(key, !_runtime.ReadVoice(output).Enabled));
        void Redraw()
        {
            if (_settingsPage != page) return;
            var settings = _runtime.ReadVoice(output);
            page.Body.Children.Clear();
            var common = new List<Control> { enable };
            if (!output)
                common.Add(VoiceDropdown("VoiceInputDevice", "Microphone Input",
                    "Choose whether voice input uses the built-in microphone or a connected headset", VoiceIcons.HeadsetMic, settings.InputDevice,
                    [("auto", "System Default"), ("builtin", "Built-in Microphone"), ("headset", "Headset Microphone")],
                    value => SaveVoiceSetting("speechRecognitionInputDevice", value, Redraw)));
            common.Add(VoiceTestRow(output, () => settings.Active, () => null));
            page.Body.Children.Add(Page.Group(VoiceTitle(output), common.ToArray()));
            var rows = new List<Control>();
            if (settings.Profiles.Length == 0)
                rows.Add(Page.Empty("VoiceEmpty", Get(output ? "No synthesizers yet" : "No recognizers yet"), "",
                    output ? VoiceIcons.VolumeOff : VoiceIcons.OutlineMic));
            foreach (var profile in settings.Profiles)
            {
                var preset = VoicePreset.Lookup(output, profile.PresetId);
                var voice = preset.Voices.FirstOrDefault(v => v.Id == profile.Voice).Label ?? profile.Voice;
                var description = profile.Cloud
                    ? string.Join(" · ", new[] { Get(preset.Label), profile.Model, output ? voice : "" }.Where(x => x.Length > 0))
                    : Get(output ? "System Synthesizer" : profile.PreferOffline ? "System Recognizer · On-Device" : "System Recognizer");
                if (!profile.Cloud && output && !string.IsNullOrEmpty(profile.Language))
                    description += " · " + (VoiceLanguages().FirstOrDefault(l => l.Id == profile.Language).Label ?? profile.Language);
                var choice = new RadioButton { Name = "VoiceActive", IsChecked = settings.Active?.Id == profile.Id,
                    GroupName = "VoiceProfile", Classes = { "interactionChoice" }, IsHitTestVisible = false, Focusable = false,
                    Width = 48, Height = 48, Padding = new Thickness(12, 0) };
                var menu = MaterialControls.IconButton("VoiceProfileOptions", Get("Options"), ChatIcon(RoundedIcons.MoreVert, 24), 48);
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    OpenMessageMenu(menu, [
                        new("EditVoice", Get("Edit"), RoundedIcons.Edit, () => OpenVoiceEditor(output, fromCall, profile, false)),
                        new("DeleteVoice", Get("Delete"), RoundedIcons.Delete, async () =>
                        {
                            if (!await McpConfirmAsync(Get(output ? "Delete Synthesizer" : "Delete Recognizer"),
                                Get("Delete \"%1$s\"?").Replace("%1$s", profile.Name), "Cancel", "Delete")) return;
                            try { _runtime.DeleteVoice(output, profile.Id); Redraw(); RefreshVoiceControls(); }
                            catch (Exception error) { Notice(error.Message); }
                        }, Destructive: true)]);
                };
                var row = Page.Row("VoiceProfile", profile.Name, description, null, () =>
                {
                    try { _runtime.SelectVoice(output, profile.Id); Redraw(); RefreshVoiceControls(); }
                    catch (Exception error) { Notice(error.Message); }
                }, menu);
                row.Tag = profile.Id;
                row.Padding = new Thickness(16);
                var layout = (Grid)row.Content!;
                layout.ColumnDefinitions = new ColumnDefinitions("48,16,*,Auto");
                Grid.SetColumn(layout.Children[0], 2); Grid.SetColumn(menu, 3);
                layout.Children.Add(choice);
                rows.Add(row);
            }
            rows.Add(Page.Add("AddVoice", output ? "Add Synthesizer" : "Add Recognizer", async () =>
            {
                var type = await ChooseVoiceTypeAsync(output);
                if (type is null || page != _settingsPage) return;
                var first = VoicePreset.Options(output)[0];
                var id = Guid.NewGuid().ToString("D");
                OpenVoiceEditor(output, fromCall, type == "SYSTEM" ? new(id, "", "SYSTEM")
                    : new(id, "", "CLOUD", first.Protocol, first.Id, first.Url, first.Models[0], Voice: first.Voices.FirstOrDefault().Id ?? ""), true);
            }));
            page.Body.Children.Add(Page.Group(output ? "Synthesizers" : "Recognizers", rows.ToArray()));
        }
        Redraw();
    }

    private async Task<string?> ChooseVoiceTypeAsync(bool output)
    {
        var dialog = new WebPageDialog(Get(output ? "Choose Synthesizer Type" : "Choose Recognizer Type"), ReducedMotion) { PreferredWidth = 640 };
        dialog.Surface.VerticalAlignment = VerticalAlignment.Bottom;
        dialog.Surface.CornerRadius = new CornerRadius(28, 28, 0, 0);
        dialog.Section.Margin = new Thickness(0, 0, 0, 24);
        var heading = (TextBlock)dialog.Section.Children[0];
        heading.FontSize = 22; heading.LineHeight = 28; heading.Margin = new Thickness(24, 8, 24, 16);
        var handle = new Border { CornerRadius = new CornerRadius(2), Width = 32, Height = 4,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22) };
        handle.Bind(Border.BackgroundProperty, this.GetResourceObservable("Muted"));
        dialog.Section.Children.Insert(0, handle);
        void Option(string type, string title, string hint, string icon)
        {
            var option = Page.Row("VoiceType" + type, Get(title), Get(hint), icon, () => dialog.Dismiss(type), tonal: false);
            option.Margin = new Thickness(8, 0);
            option.Padding = new Thickness(8, 16);
            option.CornerRadius = new CornerRadius(24);
            dialog.Section.Children.Add(option);
        }
        Option("CLOUD", "Remote", output ? "Synthesize speech with a cloud text-to-speech API" : "Upload the recording to a speech-to-text API", RoundedIcons.Api);
        Option("SYSTEM", output ? "System Synthesizer" : "System Recognizer", output
            ? "Use the text-to-speech engine installed on this device" : "Use the speech service installed on this device", VoiceIcons.PhoneAndroid);
        return await OpenPageDialogAsync(dialog, dialog);
    }
}
