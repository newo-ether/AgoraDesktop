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

internal sealed class ImageSettings
{
    private readonly IImageModels settings;
    private readonly DesktopSettingsStore preferences;
    private readonly IToolSettingsHost surface;
    private readonly DesktopSettingsPage page;
    private readonly SettingsModelPicker picker;

    public ImageSettings(IImageModels settings, DesktopSettingsStore preferences, IToolSettingsHost surface, DesktopSettingsPage page)
    {
        this.settings = settings;
        this.preferences = preferences;
        this.surface = surface;
        this.page = page;
        picker = new(settings, preferences, surface, page);
    }

    private JsonObject ImageOptions() => JsonNode.Parse(preferences.Read().Json)!.AsObject();

    private void SaveImageOption(string key, JsonNode? value, Action? render = null)
    {
        if (!surface.IsCurrent(page)) return;
        try
        {
            preferences.Update(root =>
            {
                if (value is null) root.Remove(key);
                else root[key] = value;
            });
            render?.Invoke();
            surface.ToolsChanged();
        }
        catch (Exception error) { surface.Notice(error.Message); }
    }

    private Button ImageSettingSwitch(string key, string title, string description, string icon, Action render) =>
        DesktopSettingsPage.Switch("Setting" + key, title, description, icon,
            () => ImageOptions()[key]?.GetValue<bool>() == true,
            () => SaveImageOption(key, ImageOptions()[key]?.GetValue<bool>() != true, render));

    public void RenderGeneration()
    {
        if (!surface.IsCurrent(page)) return;
        var body = page.Body;
        if (body.Children.Count == 0)
        {
            picker.ShowAll = false;
            body.Children.Add(DesktopSettingsPage.Group("Image Generation", ImageSettingSwitch("imageGenEnabled", "Enable Image Generation",
                "Let the model create images via a tool call", AddPhotoAlternateIcon, RenderGeneration)));
        }
        else body.Children.RemoveRange(1, body.Children.Count - 1);
        // Detaching the old size editor flushes its pending 500 ms save.
        var options = ImageOptions();
        if (options["imageGenEnabled"]?.GetValue<bool>() != true) return;
        string? selected = options["imageGenModel"]?.GetValue<string>();
        body.Children.Add(DesktopSettingsPage.Group("Image Model", picker.Row("ImageGenerationModel", selected, "No model selected",
            async () => await picker.SelectAsync("Select Image Model", settings.ImageGenerationModels(), selected,
                id => SaveImageOption("imageGenModel", id, RenderGeneration), true))));
        var values = (options["imageGenSize"]?.GetValue<string>() ?? "").Split(['x', 'X'], 2, StringSplitOptions.TrimEntries);
        TextBox SizeInput(string name, int index)
        {
            var field = new MaterialTextField { Name = name, PlaceholderText = "1024",
                Text = values.ElementAtOrDefault(index) is { Length: > 0 } size ? size : "1024",
                CornerRadius = new CornerRadius(16), FontSize = 13, LineHeight = 19, LetterSpacing = .25, MinHeight = 56, Padding = new Thickness(16),
                VerticalContentAlignment = VerticalAlignment.Center };
            field.Bind(TextBox.ForegroundProperty, page.GetResourceObservable("Muted"));
            return field;
        }
        var width = SizeInput("ImageGenWidth", 0);
        var height = SizeInput("ImageGenHeight", 1);
        var separator = new TextBlock { Text = "×", FontSize = 16, FontWeight = FontWeight.Medium, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };
        separator.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), Children = { width, separator, height } };
        Grid.SetColumn(separator, 1); Grid.SetColumn(height, 2);
        var save = new SettingsTextSave(surface, page, fields);
        foreach (var field in new[] { width, height })
            field.TextChanging += (_, _) =>
            {
                string? w = width.Text?.Trim(), h = height.Text?.Trim();
                save.Schedule(() =>
                {
                    if (string.IsNullOrEmpty(w) || string.IsNullOrEmpty(h)) return;
                    preferences.Update(root => root["imageGenSize"] = $"{w}x{h}");
                    if (surface.IsCurrent(page)) surface.ToolsChanged();
                });
            };
        body.Children.Add(DesktopSettingsPage.Group("Default Size",
            DesktopSettingsPage.IconFieldRow("ImageGenerationSize", AspectRatioIcon, UiText.Get("Default Size"), fields)));
        fields.Margin = new Thickness(0, 8, 0, 0);
    }

    public void RenderTranscription()
    {
        if (!surface.IsCurrent(page)) return;
        var body = page.Body;
        var options = ImageOptions();
        if (body.Children.Count == 0)
            body.Children.Add(DesktopSettingsPage.Group("Image Transcription", ImageSettingSwitch("imageTranscriptionEnabled",
                "Enable Image Transcription", "Use a vision model to describe images for non-vision models", ImageRoundedIcon, RenderTranscription)));
        else body.Children.RemoveRange(1, body.Children.Count - 1);
        if (options["imageTranscriptionEnabled"]?.GetValue<bool>() != true) return;
        var models = settings.ReadEnabledModels();
        var names = settings.ReadModelNames();
        string? selected = options["imageTranscriptionModel"]?.GetValue<string>();
        var preferred = picker.Row("TranscriptionModel", selected, "Not selected", async () =>
            await picker.SelectAsync("Select Transcription Model", models, selected,
                id => SaveImageOption("imageTranscriptionModel", id, RenderTranscription)), names: names);
        preferred.Focusable = preferred.IsHitTestVisible = models.Count != 0;
        body.Children.Add(DesktopSettingsPage.Group("Transcription Model", preferred));
        var enabled = (options["imageTranscriptionEnabledModels"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        void Update(string[] additions, string? remove = null)
        {
            if (!surface.IsCurrent(page)) return;
            try
            {
                preferences.Update(root =>
                {
                    var next = (root["imageTranscriptionEnabledModels"] as JsonArray ?? []).OfType<JsonValue>()
                        .Select(item => item.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                    if (remove != null) next.Remove(remove);
                    next.UnionWith(additions);
                    root["imageTranscriptionEnabledModels"] = new JsonArray(next.Order(StringComparer.Ordinal)
                        .Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
                });
                RenderTranscription();
                surface.ToolsChanged();
            }
            catch (Exception error) { surface.Notice(error.Message); }
        }
        var rows = new List<Control>();
        if (enabled.Count == 0) rows.Add(DesktopSettingsPage.Empty("TranscriptionEmpty", UiText.Get("No models enabled"),
            UiText.Get("Add models above to enable image transcription"), RoundedIcons.Layers));
        foreach (var model in enabled.Order(StringComparer.Ordinal))
        {
            var menu = MaterialControls.IconButton("TranscriptionTargetMenu", UiText.Get("More"), new WebIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.MoreVert) }, 24);
            void OpenMenu() => surface.ShowMenu(menu, [new("RemoveTranscriptionTarget", UiText.Get("Delete"), RoundedIcons.Delete,
                () => Update([], model), Destructive: true)]);
            menu.Click += (_, e) => { e.Handled = true; OpenMenu(); };
            rows.Add(picker.Row("TranscriptionTarget", model, model, OpenMenu, menu, names: names));
        }
        var available = models.Where(m => !enabled.Contains(m.Prefixed)).ToArray();
        if (available.Length != 0)
            rows.Add(DesktopSettingsPage.Add("TranscriptionAdd", "Add Model", async () =>
                await picker.AddAsync("Add Model", available, ids => Update(ids))));
        body.Children.Add(DesktopSettingsPage.Group("Enabled Models", rows.ToArray()));
        var prompt = options["imageTranscriptionPrompt"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(prompt)) prompt = DesktopRuntime.DefaultTranscriptionPrompt;
        body.Children.Add(DesktopSettingsPage.Group("Advanced",
            DesktopSettingsPage.PromptRow("TranscriptionPrompt", "Transcription Prompt",
                "Instruction sent with each image transcription request", prompt, async () =>
                    await SettingPromptDialog.EditAsync(surface, page, "TranscriptionPromptInput", "Transcription Prompt", prompt,
                        text =>
                        {
                            preferences.Update(root =>
                            {
                                if (string.IsNullOrWhiteSpace(text)) root.Remove("imageTranscriptionPrompt");
                                else root["imageTranscriptionPrompt"] = text;
                            });
                            RenderTranscription();
                            surface.ToolsChanged();
                        })),
            new ImageQualitySettings(preferences, surface, page).Slider(options, "imageTranscriptionBatchSize", "Batch Size", "Number of images per API call (1–10)", 1, 10, 3)));
    }
}
