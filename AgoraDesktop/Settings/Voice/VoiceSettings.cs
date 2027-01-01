using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;
using static AgoraDesktop.VoiceFields;

namespace AgoraDesktop;

internal sealed class VoiceSettings
{
    private readonly IVoiceProfiles profiles;
    private readonly VoiceControlPreferences preferences;
    private readonly IVoiceSettingsHost surface;
    private readonly VoicePreview preview;
    private readonly VoiceEditor editor;
    private readonly VoiceCallSettings calls;
    private readonly VoiceDevices? devices;

    public VoiceSettings(IVoiceProfiles profiles, ISpeechService speech, VoiceControlPreferences preferences,
        IVoiceSettingsHost surface, VoiceFillerAudio filler, VoiceDevices? devices)
    {
        this.devices = devices;
        this.profiles = profiles;
        this.preferences = preferences;
        this.surface = surface;
        preview = new(profiles, speech, surface);
        editor = new(profiles, surface, preview);
        calls = new(profiles, speech, surface, filler, preferences, devices);
    }

    public bool GuardNavigation(Action leave) => editor.GuardNavigation(leave);

    public void StopPreview()
    {
        preview.Stop();
        calls.Stop();
    }

    private void OpenVoiceCallSettings() => calls.Open(output => OpenVoiceEngines(output, true));

    internal static string VoiceTitle(bool output) => output ? "Text to Speech" : "Speech to Text";

    public void Open(Page page)
    {
        var recognition = profiles.ReadVoice(false);
        var synthesis = profiles.ReadVoice(true);
        bool ready = recognition.Usable && synthesis.Usable;
        Button Entry(string id, string label, string subtitle, string icon, bool enabled, Action open)
        {
            var item = Page.Row(id, Get(label), subtitle, icon, () => { if (surface.IsCurrent(page)) open(); });
            if (!enabled) ((Grid)item.Content!).Children[0].Bind(MaterialIcon.ForegroundProperty, item.GetResourceObservable("EmptyIconInk"));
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

    private void OpenVoiceEngines(bool output, bool fromCall = false)
    {
        var page = surface.VoiceSection(output ? "tts" : "stt", VoiceTitle(output), () =>
        {
            if (fromCall) OpenVoiceCallSettings(); else surface.VoiceOverview();
        });
        string label = output ? "Read Aloud" : "Voice Input";
        string subtitle = output ? "Show a speaker button below assistant messages" : "Show a microphone button next to Send";
        void Redraw()
        {
            if (!surface.IsCurrent(page)) return;
            var settings = profiles.ReadVoice(output);
            page.Body.Children.Clear();
            // Removing a group leaves its rows parented to that group.
            var enable = SettingsChanges.Switch("VoiceEnable", label, subtitle, output ? VoiceIcons.VolumeUp : VoiceIcons.Mic,
                output ? preferences.Synthesis : preferences.Recognition, surface, page, surface.VoiceChanged);
            var common = new List<Control> { enable };
            if (devices != null) common.Add(devices.Row(output, surface, page, Redraw));
            else if (!output)
                common.Add(VoiceDropdown(surface, page, "VoiceInputDevice", "Microphone Input",
                    "Choose whether voice input uses the built-in microphone or a connected headset", VoiceIcons.HeadsetMic, settings.InputDevice,
                    [("auto", "System Default"), ("builtin", "Built-in Microphone"), ("headset", "Headset Microphone")],
                    value =>
                    {
                        if (!surface.IsCurrent(page)) return;
                        try { preferences.InputDevice.Save(settings.InputDevice, value); surface.VoiceChanged(); }
                        catch (Exception error) { surface.Notice(error.Message); }
                        Redraw();
                    }));
            common.Add(preview.Row(page, output, () => settings.Active, () => null));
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
                    : Get(output ? "System Synthesizer" : (profile.PreferOffline || DesktopPlatform.Current.AlwaysRecognizesOffline) ? "System Recognizer · On-Device" : "System Recognizer");
                if (!profile.Cloud && output && !string.IsNullOrEmpty(profile.Language))
                    description += " · " + (VoiceLanguages().FirstOrDefault(l => l.Id == profile.Language).Label ?? profile.Language);
                var choice = new MaterialRadioButton { Name = "VoiceActive", IsChecked = settings.Active?.Id == profile.Id,
                    GroupName = "VoiceProfile", IsHitTestVisible = false, Focusable = false,
                    Width = 48, Height = 48, Padding = new Thickness(12, 0) };
                var menu = MaterialControls.IconButton("VoiceProfileOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert, 24), 48);
                menu.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!surface.IsCurrent(page) || !menu.IsLoaded) return;
                    surface.ShowMenu(menu, [
                        new("EditVoice", Get("Edit"), RoundedIcons.Edit, () => { if (surface.IsCurrent(page)) editor.Open(output, profile, false, () => OpenVoiceEngines(output, fromCall)); }),
                        new("DeleteVoice", Get("Delete"), RoundedIcons.Delete, async () =>
                        {
                            if (!surface.IsCurrent(page)) return;
                            try
                            {
                                var deletion = profiles.PrepareDeletion(output, profile);
                                var question = SettingsConfirmation.Compact(surface.ReducedMotion, Get(output ? "Delete Synthesizer" : "Delete Recognizer"),
                                        Get("Delete \"%1$s\"?").Replace("%1$s", profile.Name), "Cancel", "Delete");
                                if (!await surface.Writes.DeleteAsync(surface, page, question, () => Task.Run(deletion.TryCommitAsync)) ||
                                    !surface.IsCurrent(page)) return;
                                Redraw();
                                surface.VoiceChanged();
                            }
                            catch (Exception error) { if (surface.IsCurrent(page)) surface.Notice(error.Message); }
                        }, Destructive: true)]);
                };
                var row = Page.Row("VoiceProfile", profile.Name, description, null, () =>
                {
                    if (!surface.IsCurrent(page)) return;
                    try { profiles.SelectVoice(output, profile.Id); Redraw(); surface.VoiceChanged(); }
                    catch (Exception error) { surface.Notice(error.Message); }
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
                if (!surface.IsCurrent(page)) return;
                var type = await ChooseVoiceTypeAsync(output);
                if (type is null || !surface.IsCurrent(page)) return;
                var first = VoicePreset.Options(output)[0];
                var id = Guid.NewGuid().ToString("D");
                editor.Open(output, type == "SYSTEM" ? new(id, "", "SYSTEM")
                    : new(id, "", "CLOUD", first.Protocol, first.Id, first.Url, first.Models[0], Voice: first.Voices.FirstOrDefault().Id ?? ""), true,
                    () => OpenVoiceEngines(output, fromCall));
            }));
            page.Body.Children.Add(Page.Group(output ? "Synthesizers" : "Recognizers", rows.ToArray()));
        }
        Redraw();
    }

    private async Task<string?> ChooseVoiceTypeAsync(bool output)
    {
        var dialog = new MaterialBottomSheet(output ? "Choose Synthesizer Type" : "Choose Recognizer Type", surface.ReducedMotion);
        void Option(string type, string title, string hint, string icon) =>
            dialog.AddOption("VoiceType" + type, title, hint, icon, type);
        Option("CLOUD", "Remote", output ? "Synthesize speech with a cloud text-to-speech API" : "Upload the recording to a speech-to-text API", RoundedIcons.Api);
        Option("SYSTEM", output ? "System Synthesizer" : "System Recognizer", output
            ? "Use the text-to-speech engine installed on this device" : "Use the speech service installed on this device", VoiceIcons.PhoneAndroid);
        return await surface.ShowAsync(dialog, dialog);
    }
}
