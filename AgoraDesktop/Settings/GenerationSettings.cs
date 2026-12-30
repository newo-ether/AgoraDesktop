using System;
using System.Globalization;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Execution;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

internal sealed class GenerationSettings(IGenerationSettings settings, ImagePreferences images, SettingToggle replay,
    IToolSettingsHost surface, DesktopSettingsPage page)
{
    private bool ApplyGenerationDefault(string field, double? value, bool rerender)
    {
        if (!surface.IsCurrent(page)) return false;
        try
        {
            settings.ConfigureGenerationDefault(field, value);
            if (rerender) Render();
            surface.ToolsChanged();
            return true;
        }
        catch (Exception error) { surface.Notice(error.Message); Render(); return false; }
    }

    public void Render()
    {
        if (!surface.IsCurrent(page)) return;
        var values = settings.ReadGenerationDefaults();
        var body = page.Body; body.Children.Clear();
        new ThinkingControls(settings, replay, surface, page).Render(body, Render);
        AddAttachmentDefaults(body);
        new ImageQualitySettings(images, surface, page).Render(body, Render);
        string[] fields = ["temperature", "maxTokens", "topP", "frequencyPenalty", "presencePenalty"];
        string[] titles = ["Temperature", "Max Output Tokens", "Top P", "Frequency Penalty", "Presence Penalty"];
        string[] descriptions = ["Controls randomness (0.0 = deterministic, 2.0 = creative)", "Maximum tokens in response", "Nucleus sampling threshold (0.0-1.0)",
            "Penalize token repetition (-2.0 to 2.0)", "Encourage topic diversity (-2.0 to 2.0)"];
        double?[] current = [values.Temperature, values.MaxTokens, values.TopP, values.FrequencyPenalty, values.PresencePenalty];
        var rows = new Control[fields.Length];
        for (int index = 0; index < fields.Length; index++)
        {
            string field = fields[index];
            double? saved = current[index];
            int[]? presets = field == "maxTokens" ? GenerationParameters.OutputPresets : null;
            double minimum = index < 3 ? 0 : -2;
            double maximum = presets is not null ? presets.Length - 1 : field == "topP" ? 1 : 2;
            double midpoint = presets is not null ? 3 : (minimum + maximum) / 2;
            double position = saved is null ? midpoint : presets is null ? saved.Value
                : Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - saved.Value));
            double Actual(double value) => presets is null ? value : presets[(int)Math.Round(value)];
            bool Specified(double value) => saved is not null || Math.Abs(value - midpoint) > .0001;
            rows[index] = new DesktopSettingsSlider("SettingsGeneration_" + field, titles[index], descriptions[index], GenerationSettingsIcon,
                minimum, maximum, position, presets is not null, surface.ReducedMotion,
                value => Actual(value).ToString(presets is null ? "F2" : "0", CultureInfo.InvariantCulture),
                value =>
                {
                    if (Specified(value) && ApplyGenerationDefault(field, Actual(value), false)) saved = Actual(value);
                }, Specified, () => ApplyGenerationDefault(field, null, true));
        }
        body.Children.Add(DesktopSettingsPage.Group("Default Generation Parameters", rows));
    }

    private void AddAttachmentDefaults(StackPanel body)
    {
        // Material Icons Rounded, PictureAsPdf (same 24-unit viewport as Compose).
        const string pdf = "M20 2L8 2c-1.1 0 -2 0.9 -2 2v12c0 1.1 0.9 2 2 2h12c1.1 0 2 -0.9 2 -2L22 4c0 -1.1 -0.9 -2 -2 -2ZM11.5 9.5c0 0.83 -0.67 1.5 -1.5 1.5L9 11v1.25c0 0.41 -0.34 0.75 -0.75 0.75s-0.75 -0.34 -0.75 -0.75L7.5 8c0 -0.55 0.45 -1 1 -1L10 7c0.83 0 1.5 0.67 1.5 1.5v1ZM16.5 11.5c0 0.83 -0.67 1.5 -1.5 1.5h-2c-0.28 0 -0.5 -0.22 -0.5 -0.5v-5c0 -0.28 0.22 -0.5 0.5 -0.5h2c0.83 0 1.5 0.67 1.5 1.5v3ZM20.5 7.75c0 0.41 -0.34 0.75 -0.75 0.75L19 8.5v1h0.75c0.41 0 0.75 0.34 0.75 0.75s-0.34 0.75 -0.75 0.75L19 11v1.25c0 0.41 -0.34 0.75 -0.75 0.75s-0.75 -0.34 -0.75 -0.75L17.5 8c0 -0.55 0.45 -1 1 -1h1.25c0.41 0 0.75 0.34 0.75 0.75ZM9 9.5h1v-1L9 8.5v1ZM3 6c-0.55 0 -1 0.45 -1 1v13c0 1.1 0.9 2 2 2h13c0.55 0 1 -0.45 1 -1s-0.45 -1 -1 -1L5 20c-0.55 0 -1 -0.45 -1 -1L4 7c0 -0.55 -0.45 -1 -1 -1ZM14 11.5h1v-3h-1v3Z";
        bool available = settings.ShellEnabled && settings.LocalShellEnabled;
        Button Delivery(string type, string title, string icon, string embed)
        {
            string name = "AttachmentDelivery_" + type;
            bool linked = available && settings.AttachmentAsFile(type);
            var label = new TextBlock
            {
                Name = name + "Value", Text = UiText.Get(linked ? "As File" : embed),
                FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
                MaxWidth = 150, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable(available ? "Primary" : "Muted"));
            void Save(bool value)
            {
                if (!surface.IsCurrent(page) || !label.IsLoaded) return;
                try { settings.ConfigureAttachmentAsFile(type, value); }
                catch (Exception error) { surface.Notice(error.Message); }
                Render();
            }
            Button selector = null!;
            selector = DesktopSettingsPage.Row(name, UiText.Get(title), "", icon, () => surface.ShowMenu(selector,
            [
                new MaterialMenuItem(name + "File", UiText.Get("As File"), "", () => Save(true), Selected: linked),
                new MaterialMenuItem(name + "Embed", UiText.Get(embed), "", () => Save(false), Selected: !linked)
            ]), label);
            selector.MinHeight = 64;
            selector.IsEnabled = available;
            return selector;
        }
        body.Children.Add(DesktopSettingsPage.Group("Attachments",
            Delivery("image", "Photos", ChatIcons.Image, "Embed Image"),
            Delivery("video", "Videos", ChatIcons.Video, "Embed Frames"),
            Delivery("pdf", "PDF", pdf, "Embed Pages"),
            Delivery("file", "Other Files", ChatIcons.AttachFile, "Embed Text")));
    }
}
