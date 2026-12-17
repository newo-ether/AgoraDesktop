using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Execution;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void SaveAgentSetting(Action<JsonObject> update, Action? redraw = null)
    {
        try
        {
            _runtime.Settings.Update(update);
            RefreshContextUsage();
            RefreshToolsRow();
            redraw?.Invoke();
        }
        catch (Exception error) { Notice(error.Message); }
    }

    private void RenderPlanSettings(Page page)
    {
        Control Option(string name, string key, string title, string description, string icon, Func<bool> read) =>
            Page.Switch(name, title, description, icon, read, () =>
            {
                bool next = !read();
                SaveAgentSetting(root => root[key] = next);
            });
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Plan",
            Option("SettingTodoEnabled", "todoEnabled", "Enable Todo List",
                "Allow the model to read and update the conversation checklist. Turning this off keeps existing lists.",
                PlanChecklistPath, () => _runtime.TodoEnabled),
            Option("SettingGoalEnabled", "goalEnabled", "Enable Goal",
                "Allow the model to read and replace the current goal.", PlanFlagPath, () => _runtime.GoalEnabled),
            Option("SettingPlanAfterCompact", "planAfterCompact", "Include Plan After Compaction",
                "Save a snapshot of the enabled goal and checklist with each new summary.",
                PlanNotePath, () => _runtime.PlanAfterCompact)));
    }

    private void RenderSubagentSettings(Page page)
    {
        void Redraw()
        {
            if (ReferenceEquals(page, _settingsPage) && _settingsDestination == "subagent") RenderSubagentSettings(page);
        }
        page.Body.Children.Clear();
        var enable = Page.Switch("subagentToolsEnabled", "Enable Subagents",
            "Allow the model to delegate work to isolated conversations. Turning this off does not stop existing subagents.",
            AgentTree, () => _runtime.SubagentsEnabled, () =>
            {
                bool next = !_runtime.SubagentsEnabled;
                SaveAgentSetting(root => root["subagentToolsEnabled"] = next, Redraw);
            });
        if (_runtime.SubagentsEnabled)
        {
            page.Body.Children.Add(Page.Group("Subagents", enable, Page.Switch("subagentDeleteEnabled", "Allow Deleting Subagents",
                "Let the parent conversation permanently delete its idle subagents to free slots. Running subagents and undelivered results are never deleted.",
                RoundedIcons.Delete, () => _runtime.SubagentDeletionEnabled, () =>
                {
                    bool next = !_runtime.SubagentDeletionEnabled;
                    SaveAgentSetting(root => root["subagentDeleteEnabled"] = next);
                })));
            AddSubagentModelGroups(page, Redraw);
        }
        else page.Body.Children.Add(Page.Group("Subagents", enable));

        bool grouped = _runtime.GroupSubagents;
        var value = new TextBlock
        {
            Text = UiText.Get(grouped ? "Grouped" : "Individual"), Width = 96, Padding = new Thickness(0, 0, 4, 0),
            TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium
        };
        value.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
        WebMenuItem Mode(string id, string label, bool selected) =>
            new("AgentDisplay_" + id, UiText.Get(label), "", () =>
                SaveAgentSetting(root => root["subagentCapsuleDisplayMode"] = id, Redraw), Selected: selected);
        page.Body.Children.Add(Page.Group("Capsule Display", Page.Row("SubagentGroup", UiText.Get("Capsule Display"),
            UiText.Get("Show subagents individually or together in one capsule"), AgentTree, () =>
                OpenMessageMenu(value, [Mode("individual", "Individual", !grouped), Mode("grouped", "Grouped", grouped)]), value)));

        var total = _runtime.SubagentTotal;
        var concurrent = _runtime.SubagentConcurrent;
        var running = new DesktopSettingsSlider("AgentConcurrent", "Concurrent Subagents",
            "Maximum subagents running at the same time per parent conversation. Extra work waits; lowering this limit lets running subagents finish.",
            RoundedIcons.Tune, 1, Math.Max(2, total), concurrent, true, ReducedMotion, v => Math.Round(v).ToString(),
            v => _runtime.SetAgentLimits(total, (int)Math.Round(v)));
        running.Input.IsEnabled = total > 1;
        page.Body.Children.Add(Page.Group("Limits",
            new DesktopSettingsSlider("AgentTotal", "Total Subagents",
                "Maximum existing subagents per parent conversation, including completed ones. Lowering this limit does not stop or delete existing subagents.",
                RoundedIcons.Tune, 1, 16, total, true, ReducedMotion, v => Math.Round(v).ToString(),
                v => { _runtime.SetAgentLimits((int)Math.Round(v), _runtime.SubagentConcurrent); Redraw(); }),
            running));
    }

    private void AddSubagentModelGroups(Page page, Action redraw)
    {
        var allowed = _runtime.AgentModels().ToHashSet(StringComparer.Ordinal);
        var all = _runtime.ReadChatModels(null).Choices.Select(m => m.Reference)
            .DistinctBy(m => m.Prefixed).OrderBy(m => m.Prefixed, StringComparer.Ordinal).ToArray();
        var add = all.Where(m => !allowed.Contains(m.Prefixed)).ToArray();
        var selected = all.Where(m => allowed.Contains(m.Prefixed)).ToArray();
        var recommended = _runtime.RecommendedAgentModel is { } hint && allowed.Contains(hint) ? hint : null;
        var preference = ImageModelRow("AgentRecommendation", recommended, "No Preference", async () =>
        {
            if (selected.Length == 0) return;
            await SelectImageModelAsync("Recommended Model", selected, recommended, id =>
                SaveAgentSetting(root =>
                {
                    if (string.IsNullOrEmpty(id)) root.Remove("subagentRecommendedModel");
                    else root["subagentRecommendedModel"] = id;
                }, redraw), emptyChoice: "No Preference");
        });
        preference.IsHitTestVisible = preference.Focusable = selected.Length != 0;
        page.Body.Children.Add(Page.Group("Recommended Model", preference));

        void Update(string[] additions, string? remove = null) => SaveAgentSetting(root =>
        {
            var ids = (root["subagentEnabledModels"] as JsonArray)?.OfType<JsonValue>()
                .Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
            if (remove != null)
            {
                ids.Remove(remove);
                if (root["subagentRecommendedModel"]?.GetValue<string>() == remove) root.Remove("subagentRecommendedModel");
            }
            ids.UnionWith(additions);
            root["subagentEnabledModels"] = new JsonArray(ids.Order(StringComparer.Ordinal).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        }, redraw);

        var rows = new List<Control>();
        if (selected.Length == 0)
        {
            var empty = ImageModelRow("AgentModels", null, "No Models Added", () => { },
                placeholderDescription: "Add a model to start new subagents");
            empty.IsHitTestVisible = empty.Focusable = false;
            rows.Add(empty);
        }
        var names = _runtime.ReadModelNames();
        foreach (var model in selected)
        {
            var menu = MaterialControls.IconButton("AgentMenu_" + rows.Count, UiText.Get("More"), ChatIcon(RoundedIcons.MoreVert, 18), 24);
            void Open() => OpenMessageMenu(menu, [new("DeleteAgentModel", UiText.Get("Delete"), RoundedIcons.Delete,
                () => Update([], model.Prefixed), Destructive: true)]);
            menu.Click += (_, e) => { e.Handled = true; Open(); };
            rows.Add(ImageModelRow("AgentModel_" + rows.Count, model.Prefixed, model.Prefixed, Open, menu, names: names));
        }
        if (add.Length != 0)
            rows.Add(Page.Add("AgentAddModels", "Add Models", async () =>
                await AddImageModelsAsync("Add Subagent Models", add, ids => Update(ids))));
        page.Body.Children.Add(Page.Group("Models", rows.ToArray()));
    }
}
