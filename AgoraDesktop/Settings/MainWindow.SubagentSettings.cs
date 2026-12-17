using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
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
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Plan",
            Page.Switch("SettingTodoEnabled", "To-do list", "Allow the model to read and update this conversation's to-do list",
                ChecklistPath, () => _runtime.TodoEnabled, () =>
                {
                    var next = !_runtime.TodoEnabled;
                    SaveAgentSetting(root => root["todoEnabled"] = next);
                }),
            Page.Switch("SettingGoalEnabled", "Goal", "Allow the model to read and update the conversation goal",
                GoalPath, () => _runtime.GoalEnabled, () =>
                {
                    var next = !_runtime.GoalEnabled;
                    SaveAgentSetting(root => root["goalEnabled"] = next);
                })));
    }

    private void RenderSubagentSettings(Page page)
    {
        page.Body.Children.Clear();
        void Redraw() => RenderSubagentSettings(page);
        Button Toggle(string key, string title, string description, string icon, Func<bool> get) =>
            Page.Switch("Setting_" + key, title, description, icon, get, () =>
            {
                var next = !get();
                SaveAgentSetting(root => root[key] = next);
            });
        page.Body.Children.Add(Page.Group("Subagents",
            Toggle("subagentToolsEnabled", "Subagents", "Allow the model to delegate work to separate conversations",
                RoundedIcons.Layers, () => _runtime.SubagentsEnabled),
            Toggle("subagentDeleteEnabled", "Allow deletion", "Allow the model to delete idle subagents after receiving their results",
                RoundedIcons.Delete, () => _runtime.SubagentDeletionEnabled),
            Page.Switch("SubagentGroup", "Group subagents", "Show a single capsule for all subagents",
                RoundedIcons.Layers, () => _runtime.GroupSubagents, () =>
                {
                    var next = _runtime.GroupSubagents ? "individual" : "grouped";
                    SaveAgentSetting(root => root["subagentCapsuleDisplayMode"] = next);
                })));
        var total = _runtime.SubagentTotal;
        var concurrent = _runtime.SubagentConcurrent;
        page.Body.Children.Add(Page.Group("Limits",
            new DesktopSettingsSlider("AgentTotal", "Maximum subagents", "Per conversation", RoundedIcons.Person,
                1, 16, total, true, ReducedMotion, v => Math.Round(v).ToString(), v =>
                { _runtime.SetAgentLimits((int)Math.Round(v), concurrent); Redraw(); }),
            new DesktopSettingsSlider("AgentConcurrent", "Concurrent subagents", "Maximum running at once", RoundedIcons.Speed,
                1, Math.Max(2, total), concurrent, true, ReducedMotion, v => Math.Round(v).ToString(), v =>
                _runtime.SetAgentLimits(total, (int)Math.Round(v))) { IsEnabled = total > 1 }));
        var choices = _runtime.ReadChatModels(null).Choices;
        var allowed = _runtime.AgentModels().ToHashSet(StringComparer.Ordinal);
        var recommended = _runtime.RecommendedAgentModel;
        var rows = new List<Control>();
        var hints = new List<Control>();
        foreach (var choice in choices)
        {
            var id = choice.Reference.Prefixed;
            rows.Add(Page.Switch("AgentModel_" + rows.Count, choice.Label, choice.Reference.Provider, RoundedIcons.Psychology,
                () => allowed.Contains(id), () => SaveAgentSetting(root =>
                {
                    if (!allowed.Add(id))
                    {
                        allowed.Remove(id);
                        if (recommended == id) root.Remove("subagentRecommendedModel");
                    }
                    root["subagentEnabledModels"] = new JsonArray(allowed.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
                }, Redraw)));
            if (allowed.Contains(id))
                hints.Add(Page.Row("AgentRecommendation_" + hints.Count, choice.Label, choice.Reference.Provider,
                    recommended == id ? RoundedIcons.Check : RoundedIcons.Psychology,
                    () => SaveAgentSetting(root => root["subagentRecommendedModel"] = recommended == id ? null : id, Redraw)));
        }
        if (rows.Count == 0)
            rows.Add(Page.Row("AgentModels", "Models", "Enable models to use them for subagents", RoundedIcons.Psychology,
                () => NavigateSettings("models")));
        page.Body.Children.Add(Page.Group("Allowed models", rows.ToArray()));
        if (hints.Count > 0) page.Body.Children.Add(Page.Group("Recommended model", hints.ToArray()));
    }
}
