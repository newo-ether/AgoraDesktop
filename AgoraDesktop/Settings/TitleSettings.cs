using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using Agora.Storage;

namespace AgoraDesktop;

internal sealed class TitleSettings(ITitleSettings settings, DesktopSettingsStore preferences,
    ISettingsSurface surface, Page page)
{
    private async Task PickSettingsModelAsync(string title, string? selected, bool current, Action<string?> apply)
    {
        if (!surface.IsCurrent(page)) return;
        var dialog = new WebPageDialog(UiText.Get(title), surface.ReducedMotion);
        var list = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var names = settings.ReadModelNames();
        void Choice(string? id, string label)
        {
            var item = new MaterialRadioButton { Name = "SettingsModelChoice",
                Content = MaterialModelChoice.Labels(names, id, id == selected, label), Tag = id, IsChecked = id == selected,
                MinHeight = id == null ? 48 : 64, HorizontalAlignment = HorizontalAlignment.Stretch };
            item.Click += (_, _) => dialog.Dismiss(id ?? "");
            list.Children.Add(item);
        }
        if (current) Choice(null, UiText.Get("Use Current Model"));
        foreach (var choice in settings.ReadChoices()) Choice(choice.Reference.Prefixed, choice.Label);
        if (list.Children.Count == 0) list.Children.Add(new TextBlock { Text = UiText.Get("Enable a model in Models first.") });
        var cancel = MaterialControls.DialogAction("Cancel", "CancelModelChoice");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Section.Children.Add(new ScrollViewer { Content = list, MaxHeight = Math.Max(100, surface.ClientHeight - 280),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        dialog.Footer.Children.Add(cancel); dialog.Section.Children.Add(dialog.Footer);
        if (await surface.ShowAsync(dialog, list.Children.OfType<RadioButton>().FirstOrDefault() ?? (Control)cancel) is { } model && surface.IsCurrent(page))
        {
            try { apply(model.Length == 0 ? null : model); }
            catch (Exception failure) { surface.Notice(failure.Message); }
        }
    }

    public void Render()
    {
        if (!surface.IsCurrent(page)) return;
        page.Body.Children.Clear();
        Control Toggle(string key, string title, string summary, string icon, Func<bool> read) =>
            Page.Switch("Setting" + key, title, summary, icon, read, () =>
            {
                if (!surface.IsCurrent(page)) return;
                try { bool next = !read(); preferences.Update(root => root[key] = next); Render(); }
                catch (Exception failure) { surface.Notice(failure.Message); }
            }, independentSwitch: true);
        var rows = new System.Collections.Generic.List<Control> {
            Toggle("titleGenerationEnabled", "Auto-Generate Title", "Generate a title after the first response",
                RoundedIcons.Edit, () => settings.AutoGenerateTitle)
        };
        if (settings.AutoGenerateTitle)
        {
            var selected = settings.TitleModel;
            string label = selected is null ? "Use Current Model" : settings.ReadModelNames().Label(selected);
            rows.Add(Page.Row("SettingsTitleModel", UiText.Get("Title Model"), selected == null ? UiText.Get(label) : label, RoundedIcons.Layers,
                async () => await PickSettingsModelAsync("Select Title Model", selected, true, value =>
                {
                    preferences.Update(root => { if (value is null) root.Remove("titleGenerationModel"); else root["titleGenerationModel"] = value; });
                    Render();
                })));
        }
        rows.Add(Toggle("titleGenerationNotificationsEnabled", "Show Title Generation Notifications",
            "Show progress and result messages while generating titles", RoundedIcons.Notifications, () => settings.TitleNotifications));
        page.Body.Children.Add(Page.Group("Title Generation", rows.ToArray()));
        page.Body.Children.Add(Page.Group("Advanced", Page.PromptRow("SettingsTitlePrompt", "Title Prompt",
            "System instruction used when generating conversation titles", settings.TitlePrompt,
            async () => await SettingPromptDialog.EditAsync(surface, page, "TitlePrompt", "Title Prompt", settings.TitlePrompt, value =>
            {
                preferences.Update(root =>
                {
                    if (string.IsNullOrWhiteSpace(value) || value == DesktopRuntime.DefaultTitlePrompt) root.Remove("titleGenerationPrompt");
                    else root["titleGenerationPrompt"] = value;
                });
                Render();
            }))));
    }
}
