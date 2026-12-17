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

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string ContextSettingsIcon = RoundedIcons.Memory;
    private const string CompactSettingsIcon = RoundedIcons.Compress;
    private const string VisibleSettingsIcon = RoundedIcons.Visibility;

    private bool ApplyContextSetting(Func<DesktopContextOptions, DesktopContextOptions> change, bool rerender = true)
    {
        try
        {
            _runtime.ConfigureContext(change(_runtime.ReadContextOptions()));
            if (rerender) RenderContextSettings();
            RefreshContextUsage();
            return true;
        }
        catch (Exception error) { Notice(error.Message); return false; }
    }

    private void RenderContextSettings()
    {
        if (_settingsPage is null || _settingsDestination != "context") return;
        var options = _runtime.ReadContextOptions();
        var body = _settingsPage.Body; body.Children.Clear();
        Button Toggle(string name, string title, string summary, string icon, Func<DesktopContextOptions, bool> read,
            Func<DesktopContextOptions, DesktopContextOptions> change, bool rerender = false) =>
            DesktopSettingsPage.Switch(name, title, summary, icon, () => read(_runtime.ReadContextOptions()),
                () => ApplyContextSetting(change, rerender));
        var presets = GenerationParameters.ContextPresets;
        int index = Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - options.Window));
        body.Children.Add(DesktopSettingsPage.Group("Default Context Window",
            new DesktopSettingsSlider("SettingsContextWindow", "Context Window", "Maximum context available to a generation", ContextSettingsIcon,
                0, presets.Length - 1, index, true, ReducedMotion, value => ContextUsage.CompactLabel(presets[(int)Math.Round(value)]),
                value => ApplyContextSetting(current => current with { Window = presets[(int)Math.Round(value)] }, false)),
            Toggle("SettingsContextVisualize", "Visualize Context Roll-Out", "Dim messages outside the context window", VisibleSettingsIcon,
                value => value.Visualize, current => current with { Visualize = !current.Visualize })));
        var rows = new List<Control>
        {
            DesktopSettingsPage.Row("SettingsCompactModel", "Compact Model", options.Model is { } id ? _runtime.ReadModelNames().Label(id) : "Use Current Model", ModelIcon, async () => await PickCompactSettingModelAsync()),
            Toggle("SettingsAutomaticCompact", "Automatic Compact", "Summarize older context before overflow", CompactSettingsIcon,
                value => value.CompactEnabled, current => current with { CompactEnabled = !current.CompactEnabled }, rerender: true)
        };
        if (options.CompactEnabled)
            rows.Add(new DesktopSettingsSlider("SettingsCompactThreshold", "Automatic Compact Threshold", "Compact when estimated context reaches this percentage of the selected window",
                CompactSettingsIcon, 50, 100, options.ThresholdPercent, false, ReducedMotion, value => Math.Round(value) + "%",
                value => ApplyContextSetting(current => current with { ThresholdPercent = (int)Math.Round(value) }, false)));
        rows.Add(new DesktopSettingsSlider("SettingsCompactRetain", "Recent Messages to Keep", "Messages preserved verbatim after each compact", ContextSettingsIcon,
            0, 20, Math.Clamp(options.RetainCount, 0, 20), true, ReducedMotion, value => Math.Round(value).ToString(),
            value => ApplyContextSetting(current => current with { RetainCount = (int)Math.Round(value) }, false)));
        rows.Add(Toggle("SettingsCompactPreserve", "Preserve System Prompt", "Use the conversation system prompt for compaction; the Compact Prompt leads the summary request instead",
            CompactSettingsIcon, value => value.PreserveSystemPrompt, current => current with { PreserveSystemPrompt = !current.PreserveSystemPrompt }));
        rows.Add(DesktopSettingsPage.PromptRow("SettingsCompactPrompt", "Compact Prompt", "Summary instructions", options.Prompt,
            async () => await EditSettingPromptAsync("CompactSettingPrompt", "Compact Prompt", _runtime.ReadContextOptions().Prompt, value =>
            {
                _runtime.ConfigureContext(_runtime.ReadContextOptions() with { Prompt = value });
                RenderContextSettings();
                RefreshContextUsage();
            }, required: true)));
        body.Children.Add(DesktopSettingsPage.Group("Context Compact", rows.ToArray()));
    }

    private async Task PickCompactSettingModelAsync()
    {
        var dialog = new WebPageDialog("Select Compact Model", ReducedMotion);
        var settings = _runtime.Settings.Read().Element;
        var models = new HashSet<string>(StringComparer.Ordinal);
        if (_configuration is not null) models.Add(_configuration.Model);
        if (settings.TryGetProperty("chatModel", out var model) && !string.IsNullOrWhiteSpace(model.GetString())) models.Add(model.GetString()!);
        if (settings.TryGetProperty("portableSettings", out var portable) && portable.TryGetProperty("enabledModels", out var enabled))
            foreach (var value in enabled.EnumerateArray()) if (!string.IsNullOrWhiteSpace(value.GetString())) models.Add(value.GetString()!);
        var options = new StackPanel();
        var names = _runtime.ReadModelNames();
        string? selected = _runtime.ReadContextOptions().Model;
        bool restoring = false;
        void Add(string? id)
        {
            var choice = new RadioButton { Name = id is null ? "CompactSettingCurrentModel" : "CompactSettingModel", Tag = id, GroupName = "compact-setting-model",
                Classes = { "interactionChoice", "promptChoice" }, IsChecked = selected == id,
                Content = new TextBlock { Text = id is null ? "Use Current Model" : names.Label(id), FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap } };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (restoring || choice.IsChecked != true) return;
                if (ApplyContextSetting(current => current with { Model = id })) dialog.Dismiss("selected");
                else
                {
                    restoring = true;
                    try
                    {
                        foreach (var item in options.Children.OfType<RadioButton>()) item.IsChecked = Equals(item.Tag, selected);
                    }
                    finally { restoring = false; }
                }
            };
            options.Children.Add(choice);
        }
        Add(null); foreach (string id in models.Order(StringComparer.Ordinal)) Add(id);
        var cancel = PageDialogAction("Cancel", "CancelCompactSettingModel"); cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, ClientSize.Height - 240) });
        dialog.Footer.Children.Add(cancel); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, dialog);
    }
}
