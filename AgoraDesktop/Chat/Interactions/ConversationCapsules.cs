using System.Diagnostics;
using Agora.Storage;
using Avalonia.Animation;
using static AgoraDesktop.SettingsIcons;
using Avalonia.Controls.Primitives;
using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed class ConversationCapsules(
    ComposerToolsRow InteractionHost, MaterialButton DrawerToggle, ChatDetailSheet DetailLayer,
    TextBlock DetailStats, StackPanel DetailContent, Func<string> current, Func<StoredConversation?> conversation,
    Func<ChatCatalog> catalog, Func<StoredConversation, string?> source, Func<bool> grouped,
    Func<bool> reduced, Action<StoredConversation> SelectConversation)
{
    private string _conversationId => current();
    private ChatCatalog _catalog => catalog();
    private bool ReducedMotion => reduced();
    private const string AgentError = "M12 7c.55 0 1 .45 1 1v4c0 .55-.45 1-1 1s-1-.45-1-1V8c0-.55.45-1 1-1m-.01-5C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2M12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8s8 3.58 8 8s-3.58 8-8 8m1-3h-2v-2h2z";
    private const string AgentPaused = "M10 16c.55 0 1-.45 1-1V9c0-.55-.45-1-1-1s-1 .45-1 1v6c0 .55.45 1 1 1m2-14C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m0 18c-4.41 0-8-3.59-8-8s3.59-8 8-8s8 3.59 8 8s-3.59 8-8 8m2-4c.55 0 1-.45 1-1V9c0-.55-.45-1-1-1s-1 .45-1 1v6c0 .55.45 1 1 1";
    private const string CompletedPath = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2M9.29 16.29L5.7 12.7a.996.996 0 1 1 1.41-1.41L10 14.17l6.88-6.88a.996.996 0 1 1 1.41 1.41l-7.59 7.59a.996.996 0 0 1-1.41 0";
    private const string ProgressPath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16zm.5-13H11v6l5.25 3.15.75-1.23-4.5-2.67V7z";
    private const string PendingPath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16z";
    internal string? TaskSource { get; private set; }
    internal string? AgentParent { get; private set; }
    private Control? _menuVisual;
    internal void Refresh()
    {
        if (InteractionHost == null) return;
        var owner = _conversationId;
        var header = conversation() ?? _catalog.Agents.FirstOrDefault(c => c.Id == owner)
            ?? _catalog.Find(owner);
        AgentParent = SqliteConversationStore.AgentParent(header);
        TaskSource = header == null || _catalog.Find(owner) != null ? null : source(header);
        bool back = AgentParent != null || TaskSource != null;
        _menuVisual ??= DrawerToggle.Content as Control;
        if (back && ReferenceEquals(DrawerToggle.Content, _menuVisual))
        {
            DrawerToggle.Content = MaterialIcon.Create("M20 12a1 1 0 0 1-1 1H7.83l4.88 4.88a1 1 0 1 1-1.42 1.42l-6.59-6.59a1 1 0 0 1 0-1.42l6.59-6.59a1 1 0 1 1 1.42 1.42L7.83 11H19a1 1 0 0 1 1 1Z", 24);
        }
        else if (!back && _menuVisual != null) DrawerToggle.Content = _menuVisual;
        Avalonia.Automation.AutomationProperties.SetName(DrawerToggle, UiText.Get(TaskSource != null ? "Back" : AgentParent != null ? "Back to parent conversation" : "Conversations"));
        string family = AgentParent ?? owner;
        var items = new List<ComposerToolsRow.Capsule>();
        var plan = DesktopRuntime.ReadPlan(header);
        RefreshPlanDetails(plan);
        if (plan.Todos.Length > 0)
        {
            var progress = TodoProgress(plan);
            items.Add(new("todo:" + owner, progress, () => MakePlanButton(false, progress), ComposerToolsRow.PlanSlot.Todo));
        }
        if (plan.Goal != null)
        {
            var status = StatusText(plan.Goal.Status);
            items.Add(new("goal:" + owner, status, () => MakePlanButton(true, status), ComposerToolsRow.PlanSlot.Goal));
        }
        var agents = DesktopRuntime.AgentSummaries(family, _catalog.Agents, _catalog.Generating);
        if (agents.Length > 0)
        {
            if (grouped()) AddAgent("group:" + family, agents);
            else foreach (var agent in agents) AddAgent(agent.Id, [agent]);
        }
        InteractionHost.Update(family, items.ToArray(), ReducedMotion);

        void AddAgent(string key, SubagentSummary[] group)
        {
            var count = group.Count(a => a.Status == "running");
            var single = group.Length == 1 ? group[0] : null;
            var title = single?.Title ?? UiText.Get(count > 0 ? "%1$d Running" : "%1$d Subagents").Replace("%1$d", (count > 0 ? count : group.Length).ToString());
            var status = single?.Status ?? (count > 0 ? "running" : "idle");
            bool selected = group.Any(a => a.Id == owner);
            items.Add(new(key, $"{title}|{status}|{selected}|{single?.Id}", () =>
            {
                var icon = AgentIcon(status);
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 182 };
                var caption = new TextBlock { Text = UiText.Get("Subagent"), FontSize = 10, LineHeight = 12, FontWeight = FontWeight.Medium };
                caption.Bind(TemplatedControl.ForegroundProperty, InteractionHost.GetResourceObservable(selected ? "OnSelection" : "Muted"));
                labels.Children.Add(caption);
                labels.Children.Add(new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Medium,
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
                return new ToolCapsule("SubagentCapsule", title, selected, icon, labels, () =>
                {
                    if (single != null) OpenAgent(single.Id);
                    else ShowAgentChoices(family);
                });
            }));
        }
    }

    private static string StatusText(string status) => UiText.Get(status switch
    {
        "in_progress" or "active" => "In progress", "complete" or "completed" => "Completed",
        "running" => "Running", "stopped" => "Stopped", "failed" => "Failed",
        "paused" => "Paused", "blocked" => "Blocked", "idle" => "Idle", _ => "Pending"
    });

    private Control AgentIcon(string status) => status == "running" ? new MaterialCircularProgress(18, 2, ReducedMotion) :
        MaterialIcon.Create(status switch { "stopped" => AgentPaused, "failed" => AgentError, _ => AgentTree }, 18);

    private void OpenAgent(string id)
    {
        if (_catalog.Agents.FirstOrDefault(c => c.Id == id) is { } child) SelectConversation(child);
    }

    private void ShowAgentChoices(string family)
    {
        var agents = DesktopRuntime.AgentSummaries(family, _catalog.Agents, _catalog.Generating);
        var visit = DetailLayer.Open(UiText.Get("%1$d Subagents").Replace("%1$d", agents.Length.ToString()));
        foreach (var agent in agents)
        {
            var row = DesktopSettingsPage.Row("AgentChoice", agent.Title, StatusText(agent.Status), null,
                () =>
                {
                    if (!visit.IsCurrent) return;
                    DetailLayer.HideDetails();
                    OpenAgent(agent.Id);
                }, AgentIcon(agent.Status), tonal: false);
            row.CornerRadius = new CornerRadius(24);
            if (agent.Id == _conversationId) row.Bind(TemplatedControl.BackgroundProperty, InteractionHost.GetResourceObservable("Selection"));
            DetailContent.Children.Add(row);
        }
    }

    private ToolCapsule MakePlanButton(bool goal, string progress)
    {
        var title = UiText.Get(goal ? "Goal" : "Todo");
        var glyph = MaterialIcon.Create(goal ? PlanFlagPath : PlanChecklistPath, 18);
        glyph.Bind(TemplatedControl.ForegroundProperty, InteractionHost.GetResourceObservable("Primary"));
        var parts = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        parts.Children.Add(new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold });
        var meta = new TextBlock { Text = progress, FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        meta.Bind(TemplatedControl.ForegroundProperty, InteractionHost.GetResourceObservable("Muted"));
        parts.Children.Add(meta);
        return new ToolCapsule(goal ? "GoalCapsule" : "TodoCapsule", title + ", " + progress, false, glyph, parts, () =>
        {
            DetailLayer.Open(title, new PlanSheet(_conversationId, goal));
            RefreshPlanDetails(DesktopRuntime.ReadPlan(conversation()));
        });
    }

    private sealed record PlanSheet(string Owner, bool Goal)
    {
        public ConversationPlan? Displayed { get; set; }
    }

    private static string TodoProgress(ConversationPlan plan) =>
        $"{plan.Todos.Count(t => t.Status == "completed")} / {plan.Todos.Length}";

    private void RefreshPlanDetails(ConversationPlan plan)
    {
        if (DetailLayer.ActiveContent is not PlanSheet sheet) return;
        if (sheet.Owner != _conversationId || (sheet.Goal ? plan.Goal == null : plan.Todos.Length == 0))
        {
            DetailLayer.HideDetails();
            return;
        }
        // A plan can change content or active step without changing its count.
        if (sheet.Displayed is { } old && (sheet.Goal ? old.Goal == plan.Goal : old.Todos.SequenceEqual(plan.Todos))) return;
        sheet.Displayed = plan;
        DetailStats.Text = sheet.Goal ? StatusText(plan.Goal!.Status) : TodoProgress(plan);
        DetailStats.IsVisible = true;
        DetailContent.Children.Clear();
        if (sheet.Goal && plan.Goal is { } objective) Add(objective.Objective, objective.Status);
        else foreach (var item in plan.Todos) Add(item.Content, item.Status);

        void Add(string text, string state)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,12,*"), Margin = new Thickness(0, 12) };
            var icon = MaterialIcon.Create(state switch { "active" or "in_progress" => ProgressPath, "completed" or "complete" => CompletedPath, _ => PendingPath }, 20);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Bind(TemplatedControl.ForegroundProperty, InteractionHost.GetResourceObservable(state is "active" or "in_progress" ? "Primary" : "Muted"));
            Avalonia.Automation.AutomationProperties.SetName(icon, StatusText(state));
            row.Children.Add(icon);
            var label = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
            Grid.SetColumn(label, 2); row.Children.Add(label);
            DetailContent.Children.Add(row);
        }
    }
}
