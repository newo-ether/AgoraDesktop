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
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private JsonObject ImageOptions() => JsonNode.Parse(_runtime.Settings.Read().Json)!.AsObject();

    private void SaveImageOption(string key, JsonNode? value, Action? render = null)
    {
        try
        {
            _runtime.Settings.Update(root => root[key] = value);
            render?.Invoke();
            RefreshContextUsage();
        }
        catch (Exception error) { Notice(error.Message); }
    }

    private Button ImageSettingSwitch(string key, string title, string description, Action render) =>
        DesktopSettingsPage.Switch("Setting" + key, title, description, WebChatIcons.Image,
            () => ImageOptions()[key]?.GetValue<bool>() == true,
            () => SaveImageOption(key, ImageOptions()[key]?.GetValue<bool>() != true, render));

    private void RenderImageGenerationSettings()
    {
        if (_settingsPage is null || _settingsDestination != "imagegen") return;
        var body = _settingsPage.Body;
        body.Children.Clear();
        var options = ImageOptions();
        body.Children.Add(DesktopSettingsPage.Group("Image Generation", ImageSettingSwitch("imageGenEnabled", "Enable Image Generation",
            "Let the model create images via a tool call", RenderImageGenerationSettings)));
        if (options["imageGenEnabled"]?.GetValue<bool>() != true) return;
        string? selected = options["imageGenModel"]?.GetValue<string>();
        body.Children.Add(DesktopSettingsPage.Group("Image Model", DesktopSettingsPage.Row("ImageGenerationModel",
            DesktopModelReference.TryParse(selected ?? "", out var model) ? _runtime.ReadModelNames().Label(model) : UiText.Get("No model selected"),
            model.Provider, ProviderIcons.For(model.Provider), async () => await SelectImageModelAsync("Select Image Model",
                _runtime.ImageGenerationModels(), selected, id => SaveImageOption("imageGenModel", id, RenderImageGenerationSettings), true))));
        var values = (options["imageGenSize"]?.GetValue<string>() ?? "1024x1024").Split('x', 'X');
        TextBox SizeInput(string name, int index) => new() { Name = name, Classes = { "materialField" }, PlaceholderText = "1024",
            Text = values.ElementAtOrDefault(index) ?? "1024", MaxLength = 6, CornerRadius = new CornerRadius(16) };
        var width = SizeInput("ImageGenWidth", 0);
        var height = SizeInput("ImageGenHeight", 1);
        var separator = new TextBlock { Text = "×", Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };
        separator.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurfaceVariant"));
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), Children = { width, separator, height } };
        Grid.SetColumn(separator, 1); Grid.SetColumn(height, 2);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        void Changed()
        {
            timer.Stop();
            if (int.TryParse(width.Text, out var w) && int.TryParse(height.Text, out var h) && w > 0 && h > 0)
                SaveImageOption("imageGenSize", $"{w}x{h}");
        }
        timer.Tick += (_, _) => Changed();
        fields.DetachedFromVisualTree += (_, _) => { if (timer.IsEnabled) Changed(); };
        foreach (var field in new[] { width, height })
            field.TextChanging += (_, _) => { timer.Stop(); timer.Start(); };
        body.Children.Add(DesktopSettingsPage.Group("Default Size",
            DesktopSettingsPage.IconFieldRow("ImageGenerationSize", WebChatIcons.Image, UiText.Get("Default Size"), fields)));
    }

    private void RenderTranscriptionSettings()
    {
        if (_settingsPage is null || _settingsDestination != "transcription") return;
        var body = _settingsPage.Body;
        body.Children.Clear();
        var options = ImageOptions();
        body.Children.Add(DesktopSettingsPage.Group("Image Transcription", ImageSettingSwitch("imageTranscriptionEnabled",
            "Enable Image Transcription", "Use a vision model to describe images for non-vision models", RenderTranscriptionSettings)));
        if (options["imageTranscriptionEnabled"]?.GetValue<bool>() != true) return;
        var models = _runtime.ReadChatModels(null).Choices.Select(c => c.Reference).ToArray();
        string? selected = options["imageTranscriptionModel"]?.GetValue<string>();
        var names = _runtime.ReadModelNames();
        body.Children.Add(DesktopSettingsPage.Group("Transcription Model", DesktopSettingsPage.Row("TranscriptionModel",
            selected is null ? UiText.Get("Not selected") : names.Label(selected), "", ModelIcon,
            async () => await SelectImageModelAsync("Select Transcription Model", models, selected,
                id => SaveImageOption("imageTranscriptionModel", id, RenderTranscriptionSettings)))));
        var enabled = (options["imageTranscriptionEnabledModels"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        void Update(string id, bool add)
        {
            if (add) enabled.Add(id); else enabled.Remove(id);
            SaveImageOption("imageTranscriptionEnabledModels", new JsonArray(enabled.Order().Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                RenderTranscriptionSettings);
        }
        var rows = new List<Control>
        {
            DesktopSettingsPage.Add("TranscriptionAdd", "Add Model", async () => await SelectImageModelAsync("Add Model",
                models.Where(m => !enabled.Contains(m.Prefixed)), null, id => Update(id, true)))
        };
        if (enabled.Count == 0) rows.Add(DesktopSettingsPage.Empty("TranscriptionEmpty", "No models enabled",
            "Add models above to enable image transcription", ModelIcon));
        foreach (var model in enabled.Order())
        {
            var remove = SettingsControls.Action(RoundedIcons.Delete, "Remove");
            remove.Click += (_, e) => { e.Handled = true; Update(model, false); };
            rows.Add(DesktopSettingsPage.Row("TranscriptionTarget", names.Label(model), model, ModelIcon, () => { }, remove));
        }
        body.Children.Add(DesktopSettingsPage.Group("Enabled Models", rows.ToArray()));
        var prompt = options["imageTranscriptionPrompt"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(prompt)) prompt = DesktopRuntime.DefaultTranscriptionPrompt;
        body.Children.Add(DesktopSettingsPage.Group(null,
            DesktopSettingsPage.PromptRow("TranscriptionPrompt", "Transcription Prompt",
                "Instruction sent with each image transcription request", prompt, async () =>
                    await EditSettingPromptAsync("TranscriptionPromptInput", "Transcription Prompt", prompt,
                        text => SaveImageOption("imageTranscriptionPrompt", text, RenderTranscriptionSettings), required: false)),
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

    private async Task SelectImageModelAsync(string title, IEnumerable<DesktopModelReference> models, string? selected,
        Action<string> save, bool imagesOnly = false)
    {
        var dialog = new WebPageDialog(UiText.Get(title), ReducedMotion);
        var panel = new StackPanel();
        var names = _runtime.ReadModelNames();
        var manual = (ImageOptions()["customModels"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.GetValue<string>()).ToHashSet();
        var all = models.OrderBy(m => m.Prefixed, StringComparer.OrdinalIgnoreCase).ToArray();
        var likely = all.Where(m => manual.Contains(m.Prefixed) || m.Prefixed == selected ||
            ImageModelTerms.Any(term => m.Model.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        bool showAll = !imagesOnly;
        void Refresh()
        {
            panel.Children.Clear();
            foreach (var model in showAll || likely.Length == 0 ? all : likely)
            {
                var choice = new RadioButton { Name = "ImageModelChoice", Tag = model.Prefixed, GroupName = "image-model",
                    Classes = { "interactionChoice", "promptChoice" }, IsChecked = selected == model.Prefixed,
                    Content = new TextBlock { Text = names.Label(model), FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap } };
                choice.IsCheckedChanged += (_, _) =>
                {
                    if (choice.IsChecked != true) return;
                    save(model.Prefixed); dialog.Dismiss("selected");
                };
                panel.Children.Add(choice);
            }
            if (panel.Children.Count == 0)
                panel.Children.Add(DesktopSettingsPage.Empty("ImageModelEmpty", "No models", "", ModelIcon));
        }
        if (imagesOnly) dialog.Section.Children.Add(DesktopSettingsPage.Switch("ImageShowAll", "Show All Models", "", ModelIcon,
            () => showAll, () => { showAll = !showAll; Refresh(); }));
        Refresh();
        var cancel = PageDialogAction("Cancel", "CancelImageModel"); cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = panel, MaxHeight = Math.Max(100, ClientSize.Height - 300) });
        dialog.Footer.Children.Add(cancel); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, dialog);
    }

    private DesktopSettingsSlider ImageSlider(JsonObject options, string key, string title, string summary, int min, int max, int fallback) =>
        new("Setting" + key, title, summary, WebChatIcons.Image, min, max, Math.Clamp(options[key]?.GetValue<int>() ?? fallback, min, max),
            true, ReducedMotion, n => Math.Round(n).ToString("0"), n => SaveImageOption(key, (int)Math.Round(n), key.StartsWith("imageQuality", StringComparison.Ordinal) ? RenderGenerationSettings : null));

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
        var current = new TextBlock { Text = UiText.Get(labels[index]), FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        current.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
        selector = DesktopSettingsPage.Row("ImageQuality", "Quality Mode", summary,
            WebChatIcons.Image, () => OpenMessageMenu(selector, modes.Select((mode, i) => new WebMenuItem("ImageMode" + mode,
                UiText.Get(labels[i]), "", () => SaveImageOption("imageQualityMode", mode, RenderGenerationSettings),
                Selected: i == index)).ToArray()), current);
        var rows = new List<Control> { selector };
        if (index == 3)
        {
            rows.Add(ImageSlider(options, "imageQualityMaxLongEdge", "Maximum Long Edge", "Pixel limit for new images, screenshots, PDF pages and video frames. Small images are not enlarged.", 128, 8192, 2048));
            rows.Add(ImageSlider(options, "imageQualityJpegQuality", "JPEG Quality", "Higher values retain more detail. Transparent images use PNG.", 1, 100, 80));
        }
        body.Children.Add(DesktopSettingsPage.Group("Image Quality", rows.ToArray()));
    }
}
