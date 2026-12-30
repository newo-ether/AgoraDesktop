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

public partial class MainWindow
{
    private readonly Dictionary<string, string> _interactionPages = new();
    private readonly HashSet<string> _foldedInteractions = new();
    private readonly Dictionary<long, bool> _shellTrust = new();
    private InteractionPages? _interactionPageBody;
    private string? _interactionBodyOwner;
    private bool _interactionPageChanged;
    private InteractionAppearance? _interactionAppearance;

    private void ShellInteractionChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed || _closingRuntime) return;
        _notifications?.RefreshPrompts();
        UpdateDrawerViewport();
        RenderShellInteraction();
    });

    private void RenderShellInteraction()
    {
        var all = _runtime.Questions.Requests;
        foreach (var stale in _questionDrafts.Keys.Where(id => all.All(set => set.Id != id)).ToArray())
            _questionDrafts.Remove(stale);
        var pending = _runtime.ShellConfirmation.Pending;
        foreach (long stale in _shellTrust.Keys.Where(id => pending?.Id != id).ToArray()) _shellTrust.Remove(stale);
        var pages = new List<(string Key, ShellConfirmation? Shell, UserQuestionSet? Set, int Question)>();
        if (pending?.ConversationId == _conversationId) pages.Add(("shell:" + pending.Id, pending, null, 0));
        foreach (var set in all.Where(set => set.ConversationId == _conversationId))
            for (int index = 0; index < set.Questions.Count; index++) pages.Add(($"question:{set.Id}:{index}", null, set, index));
        if (pages.Count == 0)
        {
            _interactionAppearance?.Hide(() =>
            {
                InteractionHost.Children.Remove(_interactionAppearance!);
                _interactionAppearance = null;
                InteractionHost.IsVisible = InteractionHost.Children.Count > 0;
                if (!InteractionHost.IsVisible) InteractionHost.ResetLift();
            });
            if (_interactionAppearance is null && InteractionHost.Children.Count == 0) InteractionHost.IsVisible = false;
            _interactionPages.Remove(_conversationId);
            _foldedInteractions.Remove(_conversationId);
            _interactionPageBody = null;
            _interactionBodyOwner = null;
            _interactionPageChanged = false;
            return;
        }
        InteractionHost.IsVisible = true;
        if (_interactionAppearance is null)
        {
            _interactionAppearance = new InteractionAppearance(ReducedMotion);
            InteractionHost.Children.Add(_interactionAppearance);
        }
        string? selected = _interactionPages.GetValueOrDefault(_conversationId);
        int page = Math.Max(0, pages.FindIndex(item => item.Key == selected));
        var current = pages[page];
        _interactionPages[_conversationId] = current.Key;
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        Grid.SetColumn(navigation, 2); actions.Children.Add(navigation);
        void Move(int delta)
        {
            _interactionPageChanged = true;
            _interactionPages[_conversationId] = pages[page + delta].Key;
            RenderShellInteraction();
        }
        if (page > 0)
        {
            var back = InteractionCard.Action(UiText.Get("Back"), "InteractionBack");
            back.Click += (_, e) => { e.Handled = true; Move(-1); };
            navigation.Children.Add(back);
        }
        if (page + 1 < pages.Count)
        {
            var next = InteractionCard.Action(UiText.Get("Next"), "InteractionNext", current.Shell is null);
            next.Click += (_, e) => { e.Handled = true; Move(1); };
            navigation.Children.Add(next);
        }
        Control body;
        bool busy = current.Set?.Delivering == true;
        if (current.Shell is { } shell)
        {
            var stack = new StackPanel { Spacing = 10 };
            var command = Body(shell.Summary);
            command.FontFamily = AgoraFontCollection.Code; command.FontSize = 13; command.LineHeight = 20;
            command.TextWrapping = TextWrapping.NoWrap;
            command.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
            var code = new Border
            {
                CornerRadius = new CornerRadius(24), ClipToBounds = true,
                Child = new ScrollViewer { MaxHeight = 200, Padding = new Thickness(12), Content = command,
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }
            };
            code.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceContainerLow"));
            stack.Children.Add(code);
            var trust = new MaterialCheckBox(reduced: ReducedMotion) { Name = "TrustShellServer", HorizontalAlignment = HorizontalAlignment.Stretch, Content = new TextBlock {
                Text = UiText.Get("Always allow this server"), TextWrapping = TextWrapping.Wrap },
                IsChecked = _shellTrust.GetValueOrDefault(shell.Id) };
            trust.IsCheckedChanged += (_, _) => _shellTrust[shell.Id] = trust.IsChecked == true;
            stack.Children.Add(trust);
            body = stack;
            var deny = InteractionCard.Action(UiText.Get("Deny"), "DenyShell");
            deny.Classes.Add("denyAction");
            var allow = InteractionCard.Action(UiText.Get("Allow once"), "AllowShell", true);
            void Resolve(bool accepted)
            {
                if (!_runtime.ShellConfirmation.Resolve(shell.Id, accepted, trust.IsChecked == true)) return;
                actions.IsEnabled = false; stack.IsEnabled = false;
            }
            deny.Click += (_, e) => { e.Handled = true; Resolve(false); };
            allow.Click += (_, e) => { e.Handled = true; Resolve(true); };
            navigation.Children.Add(deny); navigation.Children.Add(allow);
        }
        else
        {
            body = QuestionBody(current.Set!, current.Question, actions, navigation, page == pages.Count - 1);
        }
        if (_interactionBodyOwner != _conversationId)
        {
            _interactionBodyOwner = _conversationId;
            _interactionPageBody = new InteractionPages();
        }
        var surface = _interactionPageBody!.Parent as CrossfadeSurface ?? new CrossfadeSurface(_interactionPageBody);
        if (surface.Parent is Panel previous) previous.Children.Remove(surface);
        _interactionPageBody.Show(body, _interactionPageChanged && !_foldedInteractions.Contains(_conversationId), ReducedMotion);
        _interactionPageChanged = false;
        _interactionAppearance.Show(InteractionCard.Create(new(UiText.Get(current.Shell is null ? "Ask User" : "Approval"),
            current.Shell is null ? InteractionCard.HelpGeometry : InteractionCard.TerminalGeometry, current.Shell?.Server,
            pages.Count > 1 ? $"{page + 1} / {pages.Count}" : ""), surface, actions, busy,
            _foldedInteractions.Contains(_conversationId), ReducedMotion, folded =>
            {
                if (folded) _foldedInteractions.Add(_conversationId);
                else
                {
                    _foldedInteractions.Remove(_conversationId);
                    InteractionHost.RevealEditor();
                }
            }));
    }


    private sealed class QuestionDraft(int count)
    {
        public UserAnswer[] Answers = Enumerable.Range(0, count).Select(_ => new UserAnswer([], null, false)).ToArray();
        public bool[] Own = new bool[count];
    }
    private readonly Dictionary<string, QuestionDraft> _questionDrafts = new();

    private Control QuestionBody(UserQuestionSet request, int page, Grid actions, StackPanel navigation, bool last)
    {
        if (!_questionDrafts.TryGetValue(request.Id, out var draft))
            _questionDrafts.Add(request.Id, draft = new QuestionDraft(request.Questions.Count));
        var question = request.Questions[page];
        if (question.Options.Count == 0) draft.Own[page] = true;
        var answer = draft.Answers[page];
        var selected = answer.Choices.ToHashSet(StringComparer.Ordinal);
        var panel = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(new TextBlock { Text = question.Question, FontSize = 14, LineHeight = 20,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var text = new MaterialTextField { Name = "QuestionAnswer", Text = answer.Text ?? "", PlaceholderText = UiText.Get("Your answer..."),
            Classes = { "interactionAnswer" }, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            IsVisible = draft.Own[page], MaxHeight = 114, Margin = new Thickness(0, 10, 0, 0) };
        var optionControls = new List<ToggleButton>();
        var send = InteractionCard.Action(UiText.Get("Send"), "SendAnswers", true);
        send.IsVisible = last;
        send.IsEnabled = draft.Answers.Any(a => a.Answered);
        bool updating = false;
        void SaveDraft()
        {
            string? own = draft.Own[page] ? text.Text?.Trim() : null;
            draft.Answers[page] = new UserAnswer(question.Options.Where(selected.Contains).ToArray(), own,
                selected.Count > 0 || !string.IsNullOrWhiteSpace(own));
            send.IsEnabled = draft.Answers.Any(a => a.Answered);
        }
        ToggleButton Choice(string label, bool chosen)
        {
            ToggleButton control = question.AllowMultiple ? new MaterialCheckBox() : new MaterialRadioButton();
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            control.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
            control.IsChecked = chosen;
            panel.Children.Add(control);
            return control;
        }
        foreach (string option in question.Options)
        {
            var control = Choice(option, selected.Contains(option));
            control.IsCheckedChanged += (_, _) =>
            {
                if (updating) return;
                updating = true;
                if (control.IsChecked == true)
                {
                    if (!question.AllowMultiple)
                    {
                        selected.Clear();
                        foreach (var other in optionControls.Where(c => c != control)) other.IsChecked = false;
                        draft.Own[page] = false; text.IsVisible = false;
                    }
                    selected.Add(option);
                }
                else selected.Remove(option);
                updating = false; SaveDraft();
            };
            optionControls.Add(control);
        }
        if (question.Options.Count != 0)
        {
            var own = Choice(UiText.Get("Answer in your own words"), draft.Own[page]);
            own.Name = "CustomAnswerChoice";
            own.IsCheckedChanged += (_, _) =>
            {
                if (updating) return;
                updating = true;
                draft.Own[page] = own.IsChecked == true;
                if (draft.Own[page] && !question.AllowMultiple)
                {
                    selected.Clear();
                    foreach (var other in optionControls.Where(c => c != own)) other.IsChecked = false;
                }
                text.IsVisible = draft.Own[page];
                updating = false; SaveDraft();
                if (text.IsVisible)
                {
                    text.Focus();
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => text.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
                }
            };
            optionControls.Add(own);
        }
        text.TextChanging += (_, _) => { if (!updating) SaveDraft(); };
        panel.Children.Add(text);
        var body = new ScrollViewer { MaxHeight = 200, Content = panel, IsEnabled = !request.Delivering,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var skip = InteractionCard.Action(UiText.Get("Skip"), "SkipAnswers");
        async System.Threading.Tasks.Task Submit(bool skipped)
        {
            actions.IsEnabled = false; body.IsEnabled = false;
            try
            {
                await _runtime.Questions.SubmitAsync(request.Id, skipped
                    ? request.Questions.Select(_ => new UserAnswer([], null, false)).ToArray() : draft.Answers);
            }
            catch (Exception error)
            {
                Notice(UiText.Detail(UiText.Get("Could not deliver answers"), error.GetType().Name));
                actions.IsEnabled = true; body.IsEnabled = true;
            }
        }
        skip.Click += async (_, e) => { e.Handled = true; await Submit(true); };
        send.Click += async (_, e) => { e.Handled = true; await Submit(false); };
        actions.Children.Add(skip); navigation.Children.Add(send);
        return body;
    }

    private const string AgentError = "M12 7c.55 0 1 .45 1 1v4c0 .55-.45 1-1 1s-1-.45-1-1V8c0-.55.45-1 1-1m-.01-5C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2M12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8s8 3.58 8 8s-3.58 8-8 8m1-3h-2v-2h2z";
    private const string AgentPaused = "M10 16c.55 0 1-.45 1-1V9c0-.55-.45-1-1-1s-1 .45-1 1v6c0 .55.45 1 1 1m2-14C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m0 18c-4.41 0-8-3.59-8-8s3.59-8 8-8s8 3.59 8 8s-3.59 8-8 8m2-4c.55 0 1-.45 1-1V9c0-.55-.45-1-1-1s-1 .45-1 1v6c0 .55.45 1 1 1";
    private const string CompletedPath = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2M9.29 16.29L5.7 12.7a.996.996 0 1 1 1.41-1.41L10 14.17l6.88-6.88a.996.996 0 1 1 1.41 1.41l-7.59 7.59a.996.996 0 0 1-1.41 0";
    private const string ProgressPath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16zm.5-13H11v6l5.25 3.15.75-1.23-4.5-2.67V7z";
    private const string PendingPath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16z";
    private string? _taskSource;
    private string? _agentParent;
    private Control? _menuVisual;
    private void RefreshToolsRow()
    {
        if (InteractionHost == null) return;
        var owner = _conversationId;
        var header = _graph?.Conversation ?? _catalog.Agents.FirstOrDefault(c => c.Id == owner)
            ?? _catalog.Find(owner);
        _agentParent = SqliteConversationStore.AgentParent(header);
        _taskSource = header == null || _catalog.Find(owner) != null ? null : _runtime.TaskSource(header);
        bool back = _agentParent != null || _taskSource != null;
        _menuVisual ??= DrawerToggle.Content as Control;
        if (back && ReferenceEquals(DrawerToggle.Content, _menuVisual))
        {
            DrawerToggle.Content = MaterialIcon.Create("M20 12a1 1 0 0 1-1 1H7.83l4.88 4.88a1 1 0 1 1-1.42 1.42l-6.59-6.59a1 1 0 0 1 0-1.42l6.59-6.59a1 1 0 1 1 1.42 1.42L7.83 11H19a1 1 0 0 1 1 1Z", 24);
        }
        else if (!back && _menuVisual != null) DrawerToggle.Content = _menuVisual;
        Avalonia.Automation.AutomationProperties.SetName(DrawerToggle, UiText.Get(_taskSource != null ? "Back" : _agentParent != null ? "Back to parent conversation" : "Conversations"));
        string family = _agentParent ?? owner;
        var items = new List<ComposerToolsRow.Capsule>();
        var plan = DesktopRuntime.ReadPlan(header);
        RefreshPlanDetails(plan);
        if (plan.Todos.Length > 0)
        {
            var progress = TodoProgress(plan);
            items.Add(new("todo:" + owner, progress, () => MakePlanButton(false, progress)));
        }
        if (plan.Goal != null)
        {
            var status = StatusText(plan.Goal.Status);
            items.Add(new("goal:" + owner, status, () => MakePlanButton(true, status)));
        }
        var agents = DesktopRuntime.AgentSummaries(family, _catalog.Agents, _catalog.Generating);
        if (agents.Length > 0)
        {
            if (_runtime.GroupSubagents) AddAgent("group:" + family, agents);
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
                caption.Bind(ForegroundProperty, this.GetResourceObservable(selected ? "OnSelection" : "Muted"));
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
            if (agent.Id == _conversationId) row.Bind(BackgroundProperty, this.GetResourceObservable("Selection"));
            DetailContent.Children.Add(row);
        }
    }

    private ToolCapsule MakePlanButton(bool goal, string progress)
    {
        var title = UiText.Get(goal ? "Goal" : "Todo");
        var glyph = MaterialIcon.Create(goal ? PlanFlagPath : PlanChecklistPath, 18);
        glyph.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
        var parts = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        parts.Children.Add(new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold });
        var meta = new TextBlock { Text = progress, FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        meta.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        parts.Children.Add(meta);
        return new ToolCapsule(goal ? "GoalCapsule" : "TodoCapsule", title + ", " + progress, false, glyph, parts, () =>
        {
            DetailLayer.Open(title, new PlanSheet(_conversationId, goal));
            RefreshPlanDetails(DesktopRuntime.ReadPlan(_graph?.Conversation));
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
            icon.Bind(ForegroundProperty, this.GetResourceObservable(state is "active" or "in_progress" ? "Primary" : "Muted"));
            Avalonia.Automation.AutomationProperties.SetName(icon, StatusText(state));
            row.Children.Add(icon);
            var label = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20 };
            Grid.SetColumn(label, 2); row.Children.Add(label);
            DetailContent.Children.Add(row);
        }
    }
}
