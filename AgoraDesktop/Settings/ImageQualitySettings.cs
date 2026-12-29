using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Storage;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

internal sealed class ImageQualitySettings(DesktopSettingsStore preferences, IToolSettingsHost surface, DesktopSettingsPage page)
{
    public DesktopSettingsSlider Slider(JsonObject options, string key, string title, string summary, int min, int max, int fallback,
        string icon = ImageRoundedIcon, int[]? presets = null, Action? redraw = null)
    {
        int persisted = Math.Clamp(options[key]?.GetValue<int>() ?? fallback, min, max);
        var position = presets is null ? persisted :
            Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - persisted));
        bool batch = key == "imageTranscriptionBatchSize";
        int Value(double n) => presets is null ? (int)Math.Round(n, MidpointRounding.AwayFromZero) : presets[(int)Math.Round(n)];
        // Imported settings can contain an intermediate value. Keep the actual limit in the label
        // while the thumb rests on the closest preset, until the user moves it.
        bool initial = true;
        string Format(double n) => presets is null ? Value(n).ToString() :
            UiText.Get("%1$d px").Replace("%1$d", (initial ? persisted : Value(n)).ToString());
        DesktopSettingsSlider slider = null!;
        slider = new DesktopSettingsSlider("Setting" + key, title, summary, icon,
            presets is null ? min : 0, presets is null ? max : presets.Length - 1, position, batch || presets is not null,
            surface.ReducedMotion, Format, n =>
            {
                var value = Value(n);
                if (value == persisted || !surface.IsCurrent(page)) return;
                try
                {
                    preferences.Update(root => root[key] = value);
                    persisted = value;
                    redraw?.Invoke();
                    surface.ToolsChanged();
                }
                catch (Exception error)
                {
                    surface.Notice(error.Message);
                    if (redraw != null) redraw();
                    else slider.Input.Value = persisted;
                }
            });
        initial = false;
        slider.Input.Height = 48;
        if (!slider.Input.IsSnapToTickEnabled) slider.Input.SmallChange = 1;
        return slider;
    }

    public void Render(StackPanel body, Action redraw)
    {
        var options = JsonNode.Parse(preferences.Read().Json)!.AsObject();
        string[] modes = ["light", "balanced", "high", "custom"];
        string[] labels = ["Light", "Balanced", "High quality", "Custom"];
        int[] lengths = [1024, 2048, 4096, Math.Clamp(options["imageQualityMaxLongEdge"]?.GetValue<int>() ?? 2048, 128, 8192)];
        int[] quality = [75, 80, 95, Math.Clamp(options["imageQualityJpegQuality"]?.GetValue<int>() ?? 80, 1, 100)];
        int index = Array.IndexOf(modes, options["imageQualityMode"]?.GetValue<string>());
        if (index < 0) index = 1;
        Button selector = null!;
        var summary = UiText.Get("New images: up to %1$d px, JPEG %2$d. Existing attachments stay unchanged.")
            .Replace("%1$d", lengths[index].ToString()).Replace("%2$d", quality[index].ToString());
        var current = new TextBlock { Text = UiText.Get(labels[index]), FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
            Width = 96, Padding = new Thickness(0, 0, 4, 0), TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
        current.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Primary"));
        void SelectMode(string mode)
        {
            if (!selector.IsLoaded || !surface.IsCurrent(page)) return;
            try
            {
                preferences.Update(root => root["imageQualityMode"] = mode);
                redraw();
                surface.ToolsChanged();
            }
            catch (Exception error) { surface.Notice(error.Message); }
        }
        selector = DesktopSettingsPage.Row("ImageQuality", UiText.Get("Quality Mode"), summary,
            ImageRoundedIcon, () => surface.ShowMenu(selector, modes.Select((mode, i) => new WebMenuItem("ImageMode" + mode,
                UiText.Get(labels[i]), "", () => SelectMode(mode),
                Selected: i == index)).ToArray()), current);
        var rows = new List<Control> { selector };
        if (index == 3)
        {
            rows.Add(Slider(options, "imageQualityMaxLongEdge", "Maximum Long Edge", "Pixel limit for new images, screenshots, PDF pages and video frames. Small images are not enlarged.", 128, 8192, 2048,
                PhotoSizeSelectLargeIcon, [128, 256, 512, 1024, 2048, 4096, 8192], redraw));
            rows.Add(Slider(options, "imageQualityJpegQuality", "JPEG Quality", "Higher values retain more detail. Transparent images use PNG.", 1, 100, 80, RoundedIcons.Tune, redraw: redraw));
        }
        body.Children.Add(DesktopSettingsPage.Group("Image Quality", rows.ToArray()));
    }
}
