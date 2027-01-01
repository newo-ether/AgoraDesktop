using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed record AudioEndpoint(string Id, string Name, int Number);

internal interface IAudioDevices
{
    AudioEndpoint[] List(bool output);
    int Number(bool output, string device);
}

internal sealed class VoiceDevices(IAudioDevices catalog, VoiceControlPreferences preferences)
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
        var devices = await Task.Run(() => catalog.List(output));
        var duplicate = devices.GroupBy(d => d.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return [new("auto", Get("System Default"), -1), .. devices.Select(d => duplicate.Contains(d.Name)
            ? d with { Name = $"{d.Name} ({d.Number + 1})" } : d)];
    }

    internal async Task OpenAsync(bool output, Func<bool> current, Action<List<MaterialMenuItem>> show,
        Action<string> changed, Action<string> notice)
    {
        int owner = ++request;
        bool Valid() => owner == request && current();
        try
        {
            var field = Field(output);
            string saved = field.Read();
            var items = await Choices(output);
            if (!Valid()) return;
            string selected = Resolve(items, saved);
            show(items.Select((d, i) => new MaterialMenuItem(Key(output) + i, d.Name, "", () =>
            {
                if (!Valid()) return;
                try
                {
                    field.Save(saved, d.Id);
                    changed(d.Id);
                }
                catch (Exception error) { notice(error.Message); }
            }, Selected: selected == d.Id) { WrapLabel = true }).ToList());
        }
        catch (Exception) { if (Valid()) notice(Get("Audio device unavailable")); }
    }

    internal Button Row(bool output, IVoiceSettingsHost surface, DesktopSettingsPage page, Action redraw)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, MaxWidth = 160,
            VerticalAlignment = VerticalAlignment.Center };
        Button row = null!;
        bool Current() => surface.IsCurrent(page) && row.IsLoaded;
        row = DesktopSettingsPage.Row(Key(output), Title(output), "",
            output ? VoiceIcons.VolumeUp : VoiceIcons.HeadsetMic, () =>
            {
                if (Current()) _ = OpenAsync(output, Current, items => surface.ShowMenu(row, items),
                    _ => { surface.VoiceChanged(); redraw(); }, surface.Notice);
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
            AutomationProperties.SetName(row, Title(output) + ", " + label);
        };
        return row;
    }
}
