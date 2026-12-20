using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    // Material Icons Rounded from the same Compose 1.7.8 artifact as Agora Android.
    internal const string ImageRoundedIcon = "M21 19 V5 c0 -1.1 -0.9 -2 -2 -2 H5 c-1.1 0 -2 0.9 -2 2 v14 c0 1.1 0.9 2 2 2 h14 c1.1 0 2 -0.9 2 -2 z M8.9 13.98 l2.1 2.53 l3.1 -3.99 c0.2 -0.26 0.6 -0.26 0.8 0.01 l3.51 4.68 c0.25 0.33 0.01 0.8 -0.4 0.8 H6.02 c-0.42 0 -0.65 -0.48 -0.39 -0.81 L8.12 14 c0.19 -0.26 0.57 -0.27 0.78 -0.02 z";
    internal const string AddPhotoAlternateIcon = "M21.02 5 H19 V2.98 c0 -0.54 -0.44 -0.98 -0.98 -0.98 h-0.03 c-0.55 0 -0.99 0.44 -0.99 0.98 V5 h-2.01 c-0.54 0 -0.98 0.44 -0.99 0.98 v0.03 c0 0.55 0.44 0.99 0.99 0.99 H17 v2.01 c0 0.54 0.44 0.99 0.99 0.98 h0.03 c0.54 0 0.98 -0.44 0.98 -0.98 V7 h2.02 c0.54 0 0.98 -0.44 0.98 -0.98 v-0.04 c0 -0.54 -0.44 -0.98 -0.98 -0.98 z M16 9.01 V8 h-1.01 c-0.53 0 -1.03 -0.21 -1.41 -0.58 c-0.37 -0.38 -0.58 -0.88 -0.58 -1.44 c0 -0.36 0.1 -0.69 0.27 -0.98 H5 c-1.1 0 -2 0.9 -2 2 v12 c0 1.1 0.9 2 2 2 h12 c1.1 0 2 -0.9 2 -2 v-8.28 c-0.3 0.17 -0.64 0.28 -1.02 0.28 c-1.09 -0.01 -1.98 -0.9 -1.98 -1.99 z M15.96 19 H6 c-0.41 0 -0.65 -0.47 -0.4 -0.8 l1.98 -2.63 c0.21 -0.28 0.62 -0.26 0.82 0.02 L10 18 l2.61 -3.48 c0.2 -0.26 0.59 -0.27 0.79 -0.01 l2.95 3.68 c0.26 0.33 0.03 0.81 -0.39 0.81 z";
    internal const string AspectRatioIcon = "M18 12 c-0.55 0 -1 0.45 -1 1 v2 h-2 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 h3 c0.55 0 1 -0.45 1 -1 v-3 c0 -0.55 -0.45 -1 -1 -1 z M7 9 h2 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 L6 7 c-0.55 0 -1 0.45 -1 1 v3 c0 0.55 0.45 1 1 1 s1 -0.45 1 -1 L7 9 z M21 3 L3 3 c-1.1 0 -2 0.9 -2 2 v14 c0 1.1 0.9 2 2 2 h18 c1.1 0 2 -0.9 2 -2 L23 5 c0 -1.1 -0.9 -2 -2 -2 z M20 19.01 L4 19.01 c-0.55 0 -1 -0.45 -1 -1 L3 5.99 c0 -0.55 0.45 -1 1 -1 h16 c0.55 0 1 0.45 1 1 v12.02 c0 0.55 -0.45 1 -1 1 z";
    internal const string PhotoSizeSelectLargeIcon = "M21 15 h2 v2 h-2 v-2 z M21 11 h2 v2 h-2 v-2 z M23 19 h-2 v2 c1 0 2 -1 2 -2 z M13 3 h2 v2 h-2 L13 3 z M21 7 h2 v2 h-2 L21 7 z M21 3 v2 h2 c0 -1 -1 -2 -2 -2 z M1 7 h2 v2 L1 9 L1 7 z M17 3 h2 v2 h-2 L17 3 z M17 19 h2 v2 h-2 v-2 z M3 3 C2 3 1 4 1 5 h2 L3 3 z M9 3 h2 v2 L9 5 L9 3 z M5 3 h2 v2 L5 5 L5 3 z M1 11 v8 c0 1.1 0.9 2 2 2 h12 v-8 c0 -1.1 -0.9 -2 -2 -2 L1 11 z M3.63 18.19 l1.49 -1.91 c0.2 -0.25 0.57 -0.26 0.78 -0.01 l1.39 1.67 l2.1 -2.7 c0.2 -0.26 0.6 -0.26 0.79 0.01 l2.22 2.96 c0.25 0.33 0.01 0.8 -0.4 0.8 L4.02 19.01 c-0.41 -0.01 -0.65 -0.49 -0.39 -0.82 z";

    private JsonObject ImageOptions() => JsonNode.Parse(_runtime.Settings.Read().Json)!.AsObject();

    private void SaveImageOption(string key, JsonNode? value, Action? render = null)
    {
        try
        {
            _runtime.Settings.Update(root =>
            {
                if (value is null) root.Remove(key);
                else root[key] = value;
            });
            render?.Invoke();
            RefreshContextUsage();
        }
        catch (Exception error) { Notice(error.Message); }
    }

    private Button ImageSettingSwitch(string key, string title, string description, string icon, Action render) =>
        DesktopSettingsPage.Switch("Setting" + key, title, description, icon,
            () => ImageOptions()[key]?.GetValue<bool>() == true,
            () => SaveImageOption(key, ImageOptions()[key]?.GetValue<bool>() != true, render));

    private void RenderImageGenerationSettings()
    {
        if (_settingsPage is null || _settingsDestination != "imagegen") return;
        var body = _settingsPage.Body;
        if (body.Children.Count == 0)
        {
            _showAllImageModels = false;
            body.Children.Add(DesktopSettingsPage.Group("Image Generation", ImageSettingSwitch("imageGenEnabled", "Enable Image Generation",
                "Let the model create images via a tool call", AddPhotoAlternateIcon, RenderImageGenerationSettings)));
        }
        else body.Children.RemoveRange(1, body.Children.Count - 1);
        // Detaching the old size editor flushes its pending 500 ms save.
        var options = ImageOptions();
        if (options["imageGenEnabled"]?.GetValue<bool>() != true) return;
        string? selected = options["imageGenModel"]?.GetValue<string>();
        body.Children.Add(DesktopSettingsPage.Group("Image Model", ImageModelRow("ImageGenerationModel", selected, "No model selected",
            async () => await SelectImageModelAsync("Select Image Model", _runtime.ImageGenerationModels(), selected,
                id => SaveImageOption("imageGenModel", id, RenderImageGenerationSettings), true))));
        var values = (options["imageGenSize"]?.GetValue<string>() ?? "").Split(['x', 'X'], 2, StringSplitOptions.TrimEntries);
        TextBox SizeInput(string name, int index)
        {
            var field = new MaterialTextField { Name = name, PlaceholderText = "1024",
                Text = values.ElementAtOrDefault(index) is { Length: > 0 } size ? size : "1024",
                CornerRadius = new CornerRadius(16), FontSize = 13, LineHeight = 19, LetterSpacing = .25, MinHeight = 56, Padding = new Thickness(16),
                VerticalContentAlignment = VerticalAlignment.Center };
            field.Bind(TextBox.ForegroundProperty, this.GetResourceObservable("Muted"));
            return field;
        }
        var width = SizeInput("ImageGenWidth", 0);
        var height = SizeInput("ImageGenHeight", 1);
        var separator = new TextBlock { Text = "×", FontSize = 16, FontWeight = FontWeight.Medium, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };
        separator.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), Children = { width, separator, height } };
        Grid.SetColumn(separator, 1); Grid.SetColumn(height, 2);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        void Changed()
        {
            timer.Stop();
            var w = width.Text?.Trim();
            var h = height.Text?.Trim();
            if (!string.IsNullOrEmpty(w) && !string.IsNullOrEmpty(h)) SaveImageOption("imageGenSize", $"{w}x{h}");
        }
        timer.Tick += (_, _) => Changed();
        fields.DetachedFromVisualTree += (_, _) => { if (timer.IsEnabled) Changed(); };
        foreach (var field in new[] { width, height })
            field.TextChanging += (_, _) => { timer.Stop(); timer.Start(); };
        body.Children.Add(DesktopSettingsPage.Group("Default Size",
            DesktopSettingsPage.IconFieldRow("ImageGenerationSize", AspectRatioIcon, UiText.Get("Default Size"), fields)));
        fields.Margin = new Thickness(0, 8, 0, 0);
    }

    private void RenderTranscriptionSettings()
    {
        if (_settingsPage is null || _settingsDestination != "transcription") return;
        var body = _settingsPage.Body;
        var options = ImageOptions();
        if (body.Children.Count == 0)
            body.Children.Add(DesktopSettingsPage.Group("Image Transcription", ImageSettingSwitch("imageTranscriptionEnabled",
                "Enable Image Transcription", "Use a vision model to describe images for non-vision models", ImageRoundedIcon, RenderTranscriptionSettings)));
        else body.Children.RemoveRange(1, body.Children.Count - 1);
        if (options["imageTranscriptionEnabled"]?.GetValue<bool>() != true) return;
        var models = _runtime.ReadEnabledModels();
        var names = _runtime.ReadModelNames();
        string? selected = options["imageTranscriptionModel"]?.GetValue<string>();
        var preferred = ImageModelRow("TranscriptionModel", selected, "Not selected", async () =>
            await SelectImageModelAsync("Select Transcription Model", models, selected,
                id => SaveImageOption("imageTranscriptionModel", id, RenderTranscriptionSettings)), names: names);
        preferred.Focusable = preferred.IsHitTestVisible = models.Count != 0;
        body.Children.Add(DesktopSettingsPage.Group("Transcription Model", preferred));
        var enabled = (options["imageTranscriptionEnabledModels"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        void Update(IEnumerable<string> next) =>
            SaveImageOption("imageTranscriptionEnabledModels", new JsonArray(next.Order(StringComparer.Ordinal)
                .Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()), RenderTranscriptionSettings);
        var rows = new List<Control>();
        if (enabled.Count == 0) rows.Add(DesktopSettingsPage.Empty("TranscriptionEmpty", UiText.Get("No models enabled"),
            UiText.Get("Add models above to enable image transcription"), RoundedIcons.Layers));
        foreach (var model in enabled.Order(StringComparer.Ordinal))
        {
            var menu = MaterialControls.IconButton("TranscriptionTargetMenu", UiText.Get("More"), ChatIcon(RoundedIcons.MoreVert, 18), 24);
            void OpenMenu() => OpenMessageMenu(menu, [new("RemoveTranscriptionTarget", UiText.Get("Delete"), RoundedIcons.Delete,
                () => Update(enabled.Where(id => id != model)), Destructive: true)]);
            menu.Click += (_, e) => { e.Handled = true; OpenMenu(); };
            rows.Add(ImageModelRow("TranscriptionTarget", model, model, OpenMenu, menu, names: names));
        }
        var available = models.Where(m => !enabled.Contains(m.Prefixed)).ToArray();
        if (available.Length != 0)
            rows.Add(DesktopSettingsPage.Add("TranscriptionAdd", "Add Model", async () =>
                await AddImageModelsAsync("Add Model", available, ids => Update(enabled.Union(ids)))));
        body.Children.Add(DesktopSettingsPage.Group("Enabled Models", rows.ToArray()));
        var prompt = options["imageTranscriptionPrompt"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(prompt)) prompt = DesktopRuntime.DefaultTranscriptionPrompt;
        body.Children.Add(DesktopSettingsPage.Group("Advanced",
            DesktopSettingsPage.PromptRow("TranscriptionPrompt", "Transcription Prompt",
                "Instruction sent with each image transcription request", prompt, async () =>
                    await EditSettingPromptAsync("TranscriptionPromptInput", UiText.Get("Transcription Prompt"), prompt,
                        text => SaveImageOption("imageTranscriptionPrompt", string.IsNullOrWhiteSpace(text) ? null : text, RenderTranscriptionSettings), required: false)),
            ImageSlider(options, "imageTranscriptionBatchSize", "Batch Size", "Number of images per API call (1–10)", 1, 10, 3)));
    }

    private static readonly string[] ImageModelTerms = [
        "dall-e", "dalle", "gpt-image", "imagen", "image-generation", "imagegeneration", "nano-banana", "flash-image",
        "pro-image", "stable-diffusion", "stablediffusion", "stable-image", "stable-cascade", "sdxl", "sd3", "sd-turbo",
        "sd1.5", "sd-1", "sd-2", "sd2.", "flux", "kontext", "midjourney", "niji", "seedream", "seededit", "dreamina",
        "jimeng", "wanx", "wanxiang", "qwen-image", "ernie-vilg", "irag", "hunyuan-image", "hunyuan-dit", "hunyuandit",
        "cogview", "h3-image", "kolors", "ideogram", "recraft", "playground-v", "playgroundai", "photon", "firefly",
        "titan-image", "nova-canvas", "kandinsky", "pixart", "wuerstchen", "deepfloyd", "janus", "hidream", "auraflow",
        "omnigen", "lumina", "step1x", "step-1x", "sana-", "dreamshaper", "juggernaut", "epicrealism", "realistic-vision",
        "pony", "animagine", "illustrious", "noobai"
    ];

    private DesktopSettingsSlider ImageSlider(JsonObject options, string key, string title, string summary, int min, int max, int fallback,
        string icon = ImageRoundedIcon, int[]? presets = null)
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
        var slider = new DesktopSettingsSlider("Setting" + key, title, summary, icon,
            presets is null ? min : 0, presets is null ? max : presets.Length - 1, position, batch || presets is not null,
            ReducedMotion, Format, n =>
            {
                var value = Value(n);
                if (value == persisted) return;
                SaveImageOption(key, value, batch ? null : RenderGenerationSettings);
                persisted = value;
            });
        initial = false;
        slider.Input.Height = 48;
        if (!slider.Input.IsSnapToTickEnabled) slider.Input.SmallChange = 1;
        return slider;
    }

    private void AddImageQuality(StackPanel body)
    {
        var options = ImageOptions();
        string[] modes = ["light", "balanced", "high", "custom"];
        string[] labels = ["Light", "Balanced", "High", "Custom"];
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
        current.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
        selector = DesktopSettingsPage.Row("ImageQuality", UiText.Get("Quality Mode"), summary,
            ImageRoundedIcon, () => OpenMessageMenu(selector, modes.Select((mode, i) => new WebMenuItem("ImageMode" + mode,
                UiText.Get(labels[i]), "", () => SaveImageOption("imageQualityMode", mode, RenderGenerationSettings),
                Selected: i == index)).ToArray()), current);
        var rows = new List<Control> { selector };
        if (index == 3)
        {
            rows.Add(ImageSlider(options, "imageQualityMaxLongEdge", "Maximum Long Edge", "Pixel limit for new images, screenshots, PDF pages and video frames. Small images are not enlarged.", 128, 8192, 2048,
                PhotoSizeSelectLargeIcon, [128, 256, 512, 1024, 2048, 4096, 8192]));
            rows.Add(ImageSlider(options, "imageQualityJpegQuality", "JPEG Quality", "Higher values retain more detail. Transparent images use PNG.", 1, 100, 80, RoundedIcons.Tune));
        }
        body.Children.Add(DesktopSettingsPage.Group("Image Quality", rows.ToArray()));
    }
}
