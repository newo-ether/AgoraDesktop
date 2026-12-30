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
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;
using static AgoraDesktop.TaskPresentation;

namespace AgoraDesktop;

internal sealed class ScheduledTaskList(ITaskWorkspace workspace, IToolSettingsHost surface, TaskNavigation navigation, Page page)
{
    private int revision;
    private bool acting;
    private bool refreshing;
    private bool Current(int render) => render == revision && surface.IsCurrent(page);

    private void Edit(ScheduledAgentTask? task, int render)
    {
        if (!Current(render) || acting || surface.DialogOpen) return;
        navigation.Edit(task);
    }

    internal void Render()
    {
        if (!surface.IsCurrent(page)) return;
        try { Render(workspace.Automation.ReadTaskOverview()); }
        catch (Exception error)
        {
            int failedRender = ++revision;
            if (page.Body.Children.Count == 0) surface.Notice(Get("Failed") + " · " + error.GetType().Name);
            page.Body.Children.Clear();
            var failed = Page.Empty("TaskReadFailed", Get("Failed"), Get("Automation"), RoundedIcons.Repeat);
            page.Body.Children.Add(failed);
            WhileVisible(failed, () => { if (Current(failedRender)) Render(); });
        }
    }

    private void Render((ScheduledAgentTask[] Tasks, AutomationHistory[] History, AutomationFailure[] Failures) initial)
    {
        int render = ++revision;
        var (definitions, history, failures) = initial;
        var cards = new List<Control>();
        var countdowns = new List<(ScheduledAgentTask Task, TextBlock Text)>();
        foreach (var task in definitions)
        {
            var last = history.LastOrDefault(h => h.Kind == "task" && h.SourceId == task.Id);
            var failure = failures.FirstOrDefault(f => f.Key == "task:" + task.Id);
            var card = TaskCard(task, last, failure, render, out var summary);
            cards.Add(card);
            if (task.Enabled) countdowns.Add((task, summary));
        }
        if (cards.Count == 0) cards.Add(Page.Empty("SettingsNoTasks", UiText.Get("No tasks yet"),
            UiText.Get("Create a task to run a prompt now or on a schedule."), RoundedIcons.Repeat, compactLabels: false));
        cards.Add(Page.Add("SettingsAddTask", "New Task", () => Edit(null, render)));
        var list = Page.Group(null, cards.ToArray());
        page.Body.Children.Clear();
        if (failures.FirstOrDefault(f => f.Key == "scheduler") is { } scheduler)
        {
            var label = new TextBlock { Name = "SchedulerFailure", FontSize = 13, LineHeight = 19,
                Margin = new Thickness(16, 8), TextWrapping = TextWrapping.Wrap,
                Text = Get("Automation") + " · " + AutomationFailureLabel(scheduler) };
            label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("Error"));
            page.Body.Children.Add(label);
        }
        page.Body.Children.Add(list);
        WhileVisible(list, async () =>
        {
            if (!Current(render) || refreshing || acting) return;
            refreshing = true;
            try
            {
                var snapshot = await Task.Run(workspace.Automation.ReadTaskOverview);
                if (!Current(render) || acting) return;
                if (!definitions.SequenceEqual(snapshot.Tasks) || !history.SequenceEqual(snapshot.History)
                    || !failures.SequenceEqual(snapshot.Failures))
                {
                    Render(snapshot);
                    return;
                }
                foreach (var item in countdowns) item.Text.Text = TaskSummary(item.Task, DateTimeOffset.UtcNow);
            }
            catch (Exception error)
            {
                if (Current(render)) surface.Notice(Get("Failed") + " · " + error.GetType().Name);
            }
            finally { refreshing = false; }
        });
    }

    private Button TaskCard(ScheduledAgentTask task, AutomationHistory? last, AutomationFailure? failure, int render, out TextBlock summary)
    {
        bool running = last?.Status == "claimed";
        var icon = SettingsControls.Glyph(RoundedIcons.Repeat);
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        TextBlock Line(string text, double fontSize, double height, double top, string color, int lines = 1)
        {
            var line = new TextBlock { Text = text, FontSize = fontSize, LineHeight = height, MaxLines = lines,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = fontSize == 16 ? FontWeight.SemiBold : fontSize == 13 ? FontWeight.Normal : FontWeight.Medium,
                LetterSpacing = fontSize == 11 ? .5 : .25, Margin = new Thickness(0, top, 0, 0) };
            line.Bind(TextBlock.ForegroundProperty, line.GetResourceObservable(color));
            labels.Children.Add(line);
            return line;
        }
        Line(string.IsNullOrWhiteSpace(task.Name) ? Get("Untitled task") : task.Name, 16, 23, 0, "OnSurface");
        if (!string.IsNullOrWhiteSpace(task.Prompt)) Line(task.Prompt, 13, 19, 3, "Muted", 2);
        summary = Line(TaskSummary(task, DateTimeOffset.UtcNow), 11, 15, 5, "Muted");
        summary.Opacity = task.Enabled ? 1 : .55;
        Line(running ? Get("Running…") : last is null ? Get("Never run") : TaskString("Last run %1$s", TaskDate(last.StartedAt)),
            11, 15, 3, running ? "Primary" : "Muted");
        if (failure != null) Line(AutomationFailureLabel(failure), 11, 15, 3, "Error", 2).Name = "TaskFailure";
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (running)
        {
            var progress = new MaterialCircularProgress(24, 3, surface.ReducedMotion) { Margin = new Thickness(0, 0, 12, 0) };
            progress.Bind(MaterialCircularProgress.ForegroundProperty, progress.GetResourceObservable("Primary"));
            actions.Children.Add(progress);
        }
        else
        {
            var toggle = MaterialControls.Switch("TaskEnabled", Get("Run on Schedule"), task.Enabled, value =>
            {
                if (!Current(render) || acting || surface.DialogOpen) return Task.FromResult(task.Enabled);
                try
                {
                    if (value && task.RunAt is null && task.Cron.Length == 0) throw new InvalidOperationException(Get("Pick a schedule first."));
                    if (value) ResolveTaskModel(workspace, task.Selection);
                    workspace.Automation.SaveTaskEdit(task, task with { Enabled = value }, DateTimeOffset.UtcNow);
                    if (Current(render)) Render();
                    return Task.FromResult(value);
                }
                catch (Exception error) { if (Current(render)) surface.Notice(error.Message); return Task.FromResult(task.Enabled); }
            }, true);
            var more = MaterialControls.IconButton("TaskOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            more.Click += (_, e) =>
            {
                e.Handled = true;
                if (!Current(render) || acting) return;
                surface.ShowMenu(more, [
                    new("TaskRunNow", Get("Run Now"), RoundedIcons.PlayArrow, async () => await RunTaskFromListAsync(task, render)),
                    new("TaskDelete", Get("Delete Task"), RoundedIcons.Delete, async () => await ConfirmTaskDeleteAsync(task, render), Destructive: true)
                ]);
            };
            actions.Children.Add(toggle);
            actions.Children.Add(more);
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,8,Auto"), Children = { icon, labels, actions } };
        Grid.SetColumn(labels, 2); Grid.SetColumn(actions, 4);
        var row = new MaterialButton { Name = "SettingsTask", Tag = task.Id, Content = grid, Padding = new Thickness(18, 14, 6, 14), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        Avalonia.Automation.AutomationProperties.SetName(row, task.Name);
        row.Click += (_, _) => Edit(task, render);
        return row;
    }

    private async Task RunTaskFromListAsync(ScheduledAgentTask task, int render)
    {
        if (!Current(render) || acting || surface.DialogOpen) return;
        acting = true;
        try
        {
            ResolveTaskModel(workspace, task.Selection);
            var started = await workspace.RunTaskNowAsync(task);
            if (!Current(render)) return;
            if (started is null) surface.Notice(Get("Running…"));
            Render();
        }
        catch (Exception error) { if (Current(render)) surface.Notice(error.Message); }
        finally { acting = false; }
    }

    private async Task ConfirmTaskDeleteAsync(ScheduledAgentTask task, int render)
    {
        if (!Current(render) || acting || surface.DialogOpen) return;
        acting = true;
        try
        {
            var question = TaskDialogs.Confirm(surface.ReducedMotion, "Delete Task",
                TaskString("Delete “%1$s” and all of its execution history?", task.Name), "Delete", "Cancel");
            var deleted = await surface.Writes.DeleteAsync(surface, page, question, async () =>
            {
                await Task.Run(() => workspace.Automation.DeleteTask(task));
                return true;
            });
            if (deleted && Current(render)) Render();
        }
        catch (Exception error) { if (Current(render)) surface.Notice(error.Message); }
        finally { acting = false; }
    }
}
