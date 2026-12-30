using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Execution;
using Page = AgoraDesktop.DesktopSettingsPage;
using Agora.Storage;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

internal sealed class AgentSettings(IAgentSettings settings, AgentPreferences preferences,
    IToolSettingsHost surface, Action refreshTools)
{
    private void SaveAgentSetting(Page page, Action update, Action? redraw = null)
    {
        if (!surface.IsCurrent(page)) return;
        try
        {
            update();
            AgentChanged();
            redraw?.Invoke();
        }
        catch (Exception error) { surface.Notice(error.Message); }
    }

    private void AgentChanged()
    {
        surface.ToolsChanged();
        refreshTools();
    }

    public void RenderPlan(Page page)
    {
        Control Option(string name, SettingToggle toggle, string title, string description, string icon) =>
            SettingsChanges.Switch(name, title, description, icon, toggle, surface, page, AgentChanged);
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Plan",
            Option("SettingTodoEnabled", preferences.Todo, "Enable Todo List",
                "Allow the model to read and update the conversation checklist. Turning this off keeps existing lists.",
                PlanChecklistPath),
            Option("SettingGoalEnabled", preferences.Goal, "Enable Goal",
                "Allow the model to read and replace the current goal.", PlanFlagPath),
            Option("SettingPlanAfterCompact", preferences.PlanAfterCompact, "Include Plan After Compaction",
                "Save a snapshot of the enabled goal and checklist with each new summary.",
                PlanNotePath)));
    }

    public void RenderSubagents(Page page)
    {
        void Redraw()
        {
            if (surface.IsCurrent(page)) RenderSubagents(page);
        }
        page.Body.Children.Clear();
        var enable = SettingsChanges.Switch("subagentToolsEnabled", "Enable Subagents",
            "Allow the model to delegate work to isolated conversations. Turning this off does not stop existing subagents.",
            AgentTree, preferences.Enabled, surface, page, () => { AgentChanged(); Redraw(); });
        if (settings.SubagentsEnabled)
        {
            page.Body.Children.Add(Page.Group("Subagents", enable, SettingsChanges.Switch("subagentDeleteEnabled", "Allow Deleting Subagents",
                "Let the parent conversation permanently delete its idle subagents to free slots. Running subagents and undelivered results are never deleted.",
                RoundedIcons.Delete, preferences.Deletion, surface, page, AgentChanged)));
            AddSubagentModelGroups(page, Redraw);
        }
        else page.Body.Children.Add(Page.Group("Subagents", enable));

        string? displayMode = preferences.DisplayMode.Read();
        bool grouped = displayMode != "individual";
        var value = new TextBlock
        {
            Text = UiText.Get(grouped ? "Grouped" : "Individual"), Width = 96, Padding = new Thickness(0, 0, 4, 0),
            TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium
        };
        value.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Primary"));
        MaterialMenuItem Mode(string id, string label, bool selected) =>
            new("AgentDisplay_" + id, UiText.Get(label), "", () =>
                SaveAgentSetting(page, () => preferences.DisplayMode.Save(displayMode, id), Redraw), Selected: selected);
        page.Body.Children.Add(Page.Group("Capsule Display", Page.Row("SubagentGroup", UiText.Get("Capsule Display"),
            UiText.Get("Show subagents individually or together in one capsule"), AgentTree, () =>
                surface.ShowMenu(value, [Mode("individual", "Individual", !grouped), Mode("grouped", "Grouped", grouped)]), value)));

        var limits = settings.Limits;
        var displayed = limits.Read();
        var (total, concurrent) = displayed;
        void SetLimits(int valueToSave, bool changeTotal)
        {
            if (!surface.IsCurrent(page) || !value.IsLoaded) return;
            try
            {
                var saved = changeTotal ? limits.ChangeTotal(displayed, valueToSave) : limits.ChangeConcurrent(displayed, valueToSave);
                if (saved == null) surface.Notice(UiText.Get("Failed to submit. Please try again."));
                else if (!changeTotal && saved.Total == total) { displayed = saved; return; }
            }
            catch (Exception error) { surface.Notice(error.Message); }
            Redraw();
        }
        var running = new DesktopSettingsSlider("AgentConcurrent", "Concurrent Subagents",
            "Maximum subagents running at the same time per parent conversation. Extra work waits; lowering this limit lets running subagents finish.",
            RoundedIcons.Tune, 1, Math.Max(2, total), concurrent, true, surface.ReducedMotion, v => Math.Round(v).ToString(),
            v => SetLimits((int)Math.Round(v), false));
        running.Input.IsEnabled = total > 1;
        page.Body.Children.Add(Page.Group("Limits",
            new DesktopSettingsSlider("AgentTotal", "Total Subagents",
                "Maximum existing subagents per parent conversation, including completed ones. Lowering this limit does not stop or delete existing subagents.",
                RoundedIcons.Tune, 1, 16, total, true, surface.ReducedMotion, v => Math.Round(v).ToString(),
                v => SetLimits((int)Math.Round(v), true)),
            running));
    }

    private void AddSubagentModelGroups(Page page, Action redraw)
    {
        var picker = new SettingsModelPicker(settings, surface, page);
        var allowed = settings.AgentModels().ToHashSet(StringComparer.Ordinal);
        var all = settings.ReadChoices().Select(m => m.Reference)
            .DistinctBy(m => m.Prefixed).OrderBy(m => m.Prefixed, StringComparer.Ordinal).ToArray();
        var add = all.Where(m => !allowed.Contains(m.Prefixed)).ToArray();
        var selected = all.Where(m => allowed.Contains(m.Prefixed)).ToArray();
        var previous = settings.RecommendedAgentModel;
        var recommended = previous is { } hint && allowed.Contains(hint) ? hint : null;
        var preference = picker.Row("AgentRecommendation", recommended, "No Preference", async () =>
        {
            if (selected.Length == 0) return;
            await picker.SelectAsync("Recommended Model", selected, recommended, id =>
                SaveAgentSetting(page, () =>
                {
                    if (!preferences.TryRecommend(previous, id))
                        throw new InvalidOperationException(UiText.Get("Failed to submit. Please try again."));
                }, redraw), emptyChoice: "No Preference");
        });
        preference.IsHitTestVisible = preference.Focusable = selected.Length != 0;
        page.Body.Children.Add(Page.Group("Recommended Model", preference));

        void Update(string[] additions, string? remove = null) =>
            SaveAgentSetting(page, () => preferences.ChangeModels(additions, remove), redraw);

        var rows = new List<Control>();
        if (selected.Length == 0)
        {
            var empty = picker.Row("AgentModels", null, "No Models Added", () => { },
                placeholderDescription: "Add a model to start new subagents");
            empty.IsHitTestVisible = empty.Focusable = false;
            rows.Add(empty);
        }
        var names = settings.ReadModelNames();
        foreach (var model in selected)
        {
            var menu = MaterialControls.IconButton("AgentMenu_" + rows.Count, UiText.Get("More"), new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.MoreVert) }, 24);
            void Open() => surface.ShowMenu(menu, [new("DeleteAgentModel", UiText.Get("Delete"), RoundedIcons.Delete,
                () => Update([], model.Prefixed), Destructive: true)]);
            menu.Click += (_, e) => { e.Handled = true; Open(); };
            rows.Add(picker.Row("AgentModel_" + rows.Count, model.Prefixed, model.Prefixed, Open, menu, names: names));
        }
        if (add.Length != 0)
            rows.Add(Page.Add("AgentAddModels", "Add Models", async () =>
                await picker.AddAsync("Add Subagent Models", add, ids => Update(ids))));
        page.Body.Children.Add(Page.Group("Models", rows.ToArray()));
    }
}
