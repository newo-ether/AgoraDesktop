using System.Text.Json.Nodes;
using Agora.Execution;
using Avalonia.Controls;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ImageSettingsTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task ImageSettingsAsync(DesktopRuntime runtime)
    {
        JsonObject Options() => JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject();
        async Task Open(string name)
        {
            Click(name);
            await UntilAsync(() => Lookup<Button>("ImageModelChoice") is { IsEffectivelyVisible: true },
                name + " opens model picker");
            var choice = Find<Button>("ImageModelChoice");
            CheckModelRow(choice, name == "TranscriptionAdd");
            Check(choice.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.Name == "ModelProvider" && t.FontSize == 11 && !string.IsNullOrWhiteSpace(t.Text)),
                name + " displays provider under model");
        }
        async Task Closed() => await UntilAsync(() => Lookup<Button>("CancelImageModel") == null, "model picker closed");

        Click("SettingsNavtranscription");
        await UntilAsync(() => Lookup<Button>("SettingimageTranscriptionEnabled") is { IsEffectivelyVisible: true }, "transcription settings");
        Check(Lookup<Button>("TranscriptionModel") == null, "transcription off hides options");
        Click("SettingimageTranscriptionEnabled");
        await UntilAsync(() => Lookup<Slider>("SettingimageTranscriptionBatchSize") != null, "batch control");
        var batch = Find<Slider>("SettingimageTranscriptionBatchSize");
        Check(batch.Minimum == 1 && batch.Maximum == 10 && batch.Value == 3, "transcription batch range and default");
        await Open("TranscriptionModel");
        Click("ImageModelChoice");
        await Closed();
        Check(Options()["imageTranscriptionModel"]?.GetValue<string>() == "OpenAI:" + Model, "transcriber saved separately");
        await Open("TranscriptionAdd");
        Find<CheckBox>("ImageModelChoice").IsChecked = true;
        Click("ImageModelChoice");
        Click("CancelImageModel");
        await Closed();
        Check(Lookup<Button>("TranscriptionTarget") == null, "cancel discards target selection");
        await Open("TranscriptionAdd");
        Find<CheckBox>("ImageModelChoice").IsChecked = true;
        Click("ImageModelChoice");
        runtime.Settings.Update(root => root["imageTranscriptionEnabledModels"] = new JsonArray("Other:既有"));
        Click("AddImageModels");
        await Closed();
        Check(Lookup<Button>("TranscriptionTarget") != null && Lookup<Button>("TranscriptionAdd") == null,
            "confirmed target cannot be added twice");
        Check(Options()["imageTranscriptionEnabledModels"]!.AsArray().Select(value => value!.GetValue<string>())
            .ToHashSet().SetEquals(["OpenAI:" + Model, "Other:既有"]), "Adding a target preserves models selected while the dialog was open");
        Click("TranscriptionPrompt");
        await UntilAsync(() => Lookup<TextBox>("TranscriptionPromptInput") is { IsLoaded: true }, "Transcription instructions editable");
        var prompt = Find<TextBox>("TranscriptionPromptInput");
        prompt.Text = "识别图片 · نص";
        var attributes = File.GetAttributes(runtime.Paths.Settings);
        try
        {
            File.SetAttributes(runtime.Paths.Settings, attributes | FileAttributes.ReadOnly);
            Click("SaveTranscriptionPromptInput");
            Check(prompt.IsLoaded && prompt.Text == "识别图片 · نص" && Options()["imageTranscriptionPrompt"] == null,
                "A failed prompt save retains the same editable multilingual draft");
        }
        finally { File.SetAttributes(runtime.Paths.Settings, attributes); }
        Click("SaveTranscriptionPromptInput");
        await UntilAsync(() => !prompt.IsLoaded && Options()["imageTranscriptionPrompt"]?.GetValue<string>() == "识别图片 · نص",
            "The same prompt editor saves successfully after write access returns");
        Click("SettingimageTranscriptionEnabled");
        runtime.SetFetchedModels("OpenAI", [Model, "recraft/recraft-v4.1-flash-v2:free"]);
        Click("SettingsNavimagegen");
        await UntilAsync(() => Lookup<Button>("SettingimageGenEnabled") is { IsEffectivelyVisible: true }, "image generation settings");
        Check(Lookup<Button>("ImageGenerationModel") == null, "generation off hides options");
        Click("SettingimageGenEnabled");
        await UntilAsync(() => Lookup<TextBox>("ImageGenHeight") != null, "default size fields");
        var width = Find<TextBox>("ImageGenWidth");
        Check(width.Text == "1024" && Find<TextBox>("ImageGenHeight").Text == "1024", "default square size");
        width.Text = "1536";
        await UntilAsync(() => Options()["imageGenSize"]?.GetValue<string>() == "1536x1024", "size persisted after debounce");
        await Open("ImageGenerationModel");
        var toggle = Find<CheckBox>("ImageShowAll");
        var models = toggle.GetVisualAncestors().OfType<MaterialPageDialog>().First().GetVisualDescendants()
            .OfType<ItemsControl>().First(c => c.ItemsSource is IEnumerable<DesktopModelReference>);
        string[] Ids() => models.ItemsSource!.Cast<DesktopModelReference>().Select(m => m.Prefixed).ToArray();
        Check(Ids().Contains("OpenAI:recraft/recraft-v4.1-flash-v2:free") && !Ids().Contains("OpenAI:" + Model),
            "image filter preserves colon suffixes and hides chat models");
        toggle.IsChecked = true;
        Click("ImageShowAll");
        Check(Ids().Contains("OpenAI:" + Model), "Show All includes ordinary names");
        Click("CancelImageModel");
        await Closed();
        Check(Options()["imageGenModel"] == null, "cancel does not select a generator");
        width.Text = "2048";
        Click("SettingimageGenEnabled");
        await UntilAsync(() => !width.IsLoaded && Options()["imageGenSize"]?.GetValue<string>() == "2048x1024",
            "Disabling generation flushes the pending size edit");
        width.Text = "obsolete";
        ((ISettingsSurface)window).Writes.FlushEdits();
        Check(Options()["imageGenSize"]?.GetValue<string>() == "2048x1024", "Detached size fields cannot schedule another write");
        runtime.SetFetchedModels("OpenAI", [Model]);
    }
}
