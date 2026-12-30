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

internal sealed class ContextSettings(IContextSettings settings, IToolSettingsHost surface, DesktopSettingsPage page)
{
    private const string ContextSettingsIcon = RoundedIcons.Memory;
    private const string CompactSettingsIcon = RoundedIcons.Compress;
    private const string VisibleSettingsIcon = RoundedIcons.Visibility;

    private bool ApplyContextSetting(Func<DesktopContextOptions, DesktopContextOptions> change, bool rerender = true)
    {
        if (!surface.IsCurrent(page)) return false;
        try
        {
            settings.ConfigureContext(change(settings.ReadContextOptions()));
            if (rerender) Render();
            surface.ToolsChanged();
            return true;
        }
        catch (Exception error) { surface.Notice(error.Message); return false; }
    }

    public void Render()
    {
        if (!surface.IsCurrent(page)) return;
        var options = settings.ReadContextOptions();
        var body = page.Body; body.Children.Clear();
        Button Toggle(string name, string title, string summary, string icon, Func<DesktopContextOptions, bool> read,
            Func<DesktopContextOptions, DesktopContextOptions> change, bool rerender = false) =>
            DesktopSettingsPage.Switch(name, title, summary, icon, () => read(settings.ReadContextOptions()),
                () => ApplyContextSetting(change, rerender), independentSwitch: true);
        var presets = GenerationParameters.ContextPresets;
        int index = Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - options.Window));
        body.Children.Add(DesktopSettingsPage.Group("Default Context Window",
            new DesktopSettingsSlider("SettingsContextWindow", "Context Window", "Maximum context available to a generation", ContextSettingsIcon,
                0, presets.Length - 1, index, true, surface.ReducedMotion, value => ContextUsage.CompactLabel(presets[(int)Math.Round(value)]),
                value => ApplyContextSetting(current => current with { Window = presets[(int)Math.Round(value)] }, false)),
            Toggle("SettingsContextVisualize", "Visualize Context Roll-Out", "Dim messages outside the context window", VisibleSettingsIcon,
                value => value.Visualize, current => current with { Visualize = !current.Visualize })));
        var rows = new List<Control>
        {
            options.PreserveSystemPrompt
                ? DesktopSettingsPage.Empty("SettingsCompactModel", UiText.Get("Compact Model"),
                    UiText.Get("Uses the conversation model while Preserve Context is on"), RoundedIcons.Layers)
                : DesktopSettingsPage.Row("SettingsCompactModel", UiText.Get("Compact Model"),
                    options.Model is { } id ? settings.ReadModelNames().Label(id) : UiText.Get("Use Current Model"),
                    RoundedIcons.Layers, async () => await PickCompactSettingModelAsync()),
            Toggle("SettingsAutomaticCompact", "Automatic Compact", "Summarize older context before overflow", CompactSettingsIcon,
                value => value.CompactEnabled, current => current with { CompactEnabled = !current.CompactEnabled }, rerender: true)
        };
        if (options.CompactEnabled)
            rows.Add(new DesktopSettingsSlider("SettingsCompactThreshold", "Automatic Compact Threshold", "Compact when estimated context reaches this percentage of the selected window",
                CompactSettingsIcon, 50, 100, options.ThresholdPercent, false, surface.ReducedMotion, value => Math.Round(value) + "%",
                value => ApplyContextSetting(current => current with { ThresholdPercent = (int)Math.Round(value) }, false)));
        rows.Add(new DesktopSettingsSlider("SettingsCompactRetain", "Recent Messages to Keep", "Messages preserved verbatim after each compact", ContextSettingsIcon,
            0, 20, Math.Clamp(options.RetainCount, 0, 20), true, surface.ReducedMotion, value => Math.Round(value).ToString(),
            value => ApplyContextSetting(current => current with { RetainCount = (int)Math.Round(value) }, false)));
        rows.Add(Toggle("SettingsCompactPreserve", "Preserve Context",
            "Compact with the exact context of a normal turn — same model, system prompt, tools and generation parameters — and refuse tool calls instead of running them",
            CompactSettingsIcon, value => value.PreserveSystemPrompt, current => current with { PreserveSystemPrompt = !current.PreserveSystemPrompt }, rerender: true));
        rows.Add(DesktopSettingsPage.PromptRow("SettingsCompactPrompt", "Compact Prompt", "Summary instructions", options.Prompt,
            async () => await SettingPromptDialog.EditAsync(surface, page, "CompactSettingPrompt", "Compact Prompt", settings.ReadContextOptions().Prompt, value =>
            {
                settings.ConfigureContext(settings.ReadContextOptions() with { Prompt = value });
                Render();
                surface.ToolsChanged();
            }, required: true)));
        body.Children.Add(DesktopSettingsPage.Group("Context Compact", rows.ToArray()));
    }

    private async Task PickCompactSettingModelAsync()
    {
        if (!surface.IsCurrent(page)) return;
        var dialog = new MaterialPageDialog(UiText.Get("Select Compact Model"), surface.ReducedMotion);
        var models = settings.ReadChoices().Select(m => m.Reference.Prefixed).ToHashSet(StringComparer.Ordinal);
        var options = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var names = settings.ReadModelNames();
        string? selected = settings.ReadContextOptions().Model;
        bool restoring = false;
        void Add(string? id)
        {
            var choice = new MaterialRadioButton { Name = id is null ? "CompactSettingCurrentModel" : "CompactSettingModel", Tag = id, GroupName = "compact-setting-model",
                HorizontalAlignment = HorizontalAlignment.Stretch, Classes = { "promptChoice" }, IsChecked = selected == id,
                MinHeight = id == null ? 48 : 64, Content = MaterialModelChoice.Labels(names, id, id == selected, UiText.Get("Use Current Model")) };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (restoring || choice.IsChecked != true || !choice.IsLoaded || !dialog.Section.IsHitTestVisible) return;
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
        var cancel = MaterialControls.DialogAction("Cancel", "CancelCompactSettingModel"); cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = options, MaxHeight = Math.Max(100, surface.ClientHeight - 240),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        dialog.Footer.Children.Add(cancel); dialog.Section.Children.Add(dialog.Footer);
        await surface.ShowAsync(dialog, dialog);
    }
}
