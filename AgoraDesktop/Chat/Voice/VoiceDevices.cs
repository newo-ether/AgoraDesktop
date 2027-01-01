using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed record AudioEndpoint(string Id, string Name, int Number);

internal interface IAudioDevices
{
    AudioEndpoint[] List(bool output);
    int Number(bool output, string device);
    int DefaultOutput() => -1;
}

internal sealed class VoiceDevices(IAudioDevices? catalog, VoiceControlPreferences preferences)
{
    internal static string Resolve(AudioEndpoint[] devices, string id)
    {
        if (id is not ("headset" or "builtin")) return id;
        foreach (var item in devices)
        {
            string label = item.Name.ToLowerInvariant();
            bool headset = label.Contains("headset") || label.Contains("headphone") ||
                label.Contains("hands-free") || label.Contains("耳机");
            if (id == "headset" ? headset : !headset && (label.Contains("array") ||
                label.Contains("built-in") || label.Contains("阵列"))) return item.Id;
        }
        return "auto";
    }

    private int request;
    private SettingValue<string> Field(bool output) => output ? preferences.OutputDevice : preferences.InputDevice;
    private static string Key(bool output) => output ? "VoiceOutputDevice" : "VoiceInputDevice";
    internal static string Title(bool output) => Get(output ? "Speaker Output" : "Microphone Input");

    private async Task<AudioEndpoint[]> Choices(bool output)
    {
        if (catalog == null)
        {
            AudioEndpoint system = new("auto", Get("System Default"), -1);
            return output ? [system] : [system, new("builtin", Get("Built-in Microphone"), 0),
                new("headset", Get("Headset Microphone"), 1)];
        }
        var devices = await Task.Run(() => catalog.List(output));
        var duplicate = devices.GroupBy(d => d.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return [new("auto", Get("System Default"), -1), .. devices.Select(d => duplicate.Contains(d.Name)
            ? d with { Name = $"{d.Name} ({d.Number + 1})" } : d)];
    }

    internal async Task<string> OutputIconAsync()
    {
        if (catalog == null) return VoiceIcons.VolumeUp;
        try
        {
            string saved = Field(true).Read();
            var name = await Task.Run(() =>
            {
                var endpoints = catalog.List(true);
                string id = Resolve(endpoints, saved);
                int number = id == "auto" ? catalog.DefaultOutput() : -1;
                return endpoints.FirstOrDefault(e => id == "auto" ? e.Number == number : e.Id == id)?.Name.ToLowerInvariant() ?? "";
            });
            if (name.Contains("bluetooth") || name.Contains("蓝牙") || name.Contains("藍牙"))
                return "M17.71 7.71 12 2h-1v7.59L6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 11 14.41V22h1l5.71-5.71L13.41 12zM13 5.83l1.88 1.88L13 9.59zm1.88 10.46L13 18.17v-3.76z";
            return name.Contains("headset") || name.Contains("headphone") || name.Contains("耳机") ||
                name.Contains("耳機") || name.Contains("hands-free") ? VoiceIcons.HeadsetMic : VoiceIcons.VolumeUp;
        }
        catch (Exception) { return VoiceIcons.VolumeUp; }
    }

    internal async Task OpenAsync(bool? direction, Func<bool> current, Action<List<MaterialMenuItem>> show,
        Action<bool, string> changed, Action<string> notice)
    {
        int owner = ++request;
        bool Valid() => owner == request && current();
        try
        {
            List<MaterialMenuItem> menu = [];
            foreach (bool output in new[] { true, false })
            {
                if (direction.HasValue && direction != output) continue;
                var field = Field(output);
                string saved = field.Read();
                var items = await Choices(output);
                if (!Valid()) return;
                string selected = catalog == null ? saved : Resolve(items, saved);
                if (direction == null)
                    menu.Add(new(Key(output) + "Header", Title(output), "", () => { }, Enabled: false) { Section = true });
                if (items.All(d => d.Id != selected))
                    menu.Add(new(Key(output) + "Unavailable", Get("Audio device unavailable"), "", () => { },
                        Enabled: false, Selected: true) { WrapLabel = true });
                menu.AddRange(items.Select((d, i) => new MaterialMenuItem(Key(output) + i, d.Name, "", () =>
                {
                    if (!Valid()) return;
                    try
                    {
                        field.Save(saved, d.Id);
                        changed(output, d.Id);
                    }
                    catch (Exception error) { notice(error.Message); }
                }, Selected: selected == d.Id) { WrapLabel = true }));
            }
            show(menu);
        }
        catch (Exception) { if (Valid()) notice(Get("Audio device unavailable")); }
    }

    internal Button Row(bool output, IVoiceSettingsHost surface, DesktopSettingsPage page, Action redraw)
    {
        var text = VoiceFields.DropdownValue();
        Button row = null!;
        bool Current() => surface.IsCurrent(page) && row.IsLoaded;
        row = DesktopSettingsPage.Row(Key(output), Title(output),
            Get(output ? "Choose where to play speech" : "Choose the microphone for voice input"),
            output ? VoiceIcons.VolumeUp : VoiceIcons.HeadsetMic, () =>
            {
                if (Current()) _ = OpenAsync(output, Current, items => surface.ShowMenu(row, items),
                    (_, _) => { surface.VoiceChanged(); redraw(); }, surface.Notice);
            }, text);
        row.Loaded += async (_, _) =>
        {
            string label;
            try
            {
                string saved = Field(output).Read();
                var choices = await Choices(output);
                var selected = Resolve(choices, saved);
                label = choices.FirstOrDefault(d => d.Id == selected)?.Name ?? Get("Audio device unavailable");
            }
            catch (Exception) { label = Get("Audio device unavailable"); }
            if (!Current()) return;
            text.Text = label;
            ToolTip.SetTip(text, label);
            AutomationProperties.SetName(row, Title(output) + ", " + label);
        };
        return row;
    }
}
