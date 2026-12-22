using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private static string TaskDate(DateTimeOffset date) => date.ToLocalTime().ToString("g");
    private static string TaskString(string key, string value) => Get(key).Replace("%1$s", value);

    private static string TaskSummary(ScheduledAgentTask task, DateTimeOffset now)
    {
        if (!task.Enabled) return Get("Manual Only");
        var schedule = new TaskScheduleDraft(task);
        string label = schedule.Mode == TaskScheduleDraft.Repeat.Custom ? task.Cron : schedule.Label;
        if (task.NextFireAt is not { } next) return label;
        long seconds = Math.Max(0, (long)Math.Ceiling((next - now).TotalSeconds));
        string time = seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
        return label + " · " + TaskString("Next run: %1$s", time);
    }

    private static void WhileVisible(Control owner, Action refresh)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => refresh();
        owner.AttachedToVisualTree += (_, _) => timer.Start();
        owner.DetachedFromVisualTree += (_, _) => timer.Stop();
    }

    private static string AutomationFailureLabel(AutomationFailure failure) =>
        $"{Get("Failed")} · {TaskDate(failure.At)} · {failure.Code}";

    private void RenderTasks()
    {
        if (_settingsPage is not { } page || _settingsDestination != "tasks") return;
        (ScheduledAgentTask[] Tasks, AutomationHistory[] History, AutomationFailure[] Failures)? ReadOverview()
        {
            try { return _runtime.Automation.ReadTaskOverview(); }
            catch (Exception error)
            {
                if (page.Body.Children.Count == 0) Notice(Get("Failed") + " · " + error.GetType().Name);
                return null;
            }
        }
        var initial = ReadOverview();
        if (!initial.HasValue)
        {
            page.Body.Children.Clear();
            var failed = Page.Empty("TaskReadFailed", Get("Failed"), Get("Automation"), RoundedIcons.Repeat);
            page.Body.Children.Add(failed);
            WhileVisible(failed, () =>
            {
                if (_settingsPage == page && ReadOverview().HasValue) RenderTasks();
            });
            return;
        }
        var (definitions, history, failures) = initial.Value;
        var cards = new List<Control>();
        var countdowns = new List<(ScheduledAgentTask Task, TextBlock Text)>();
        foreach (var task in definitions)
        {
            var last = history.LastOrDefault(h => h.Kind == "task" && h.SourceId == task.Id);
            var failure = failures.FirstOrDefault(f => f.Key == "task:" + task.Id);
            var card = TaskCard(task, last, failure, out var summary);
            cards.Add(card);
            if (task.Enabled) countdowns.Add((task, summary));
        }
        if (cards.Count == 0) cards.Add(Page.Empty("SettingsNoTasks", UiText.Get("No tasks yet"),
            UiText.Get("Create a task to run a prompt now or on a schedule."), RoundedIcons.Repeat, compactLabels: false));
        cards.Add(Page.Add("SettingsAddTask", "New Task", () => EditTask(null)));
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
        WhileVisible(list, () =>
        {
            if (_settingsPage != page) return;
            if (ReadOverview() is not { } snapshot) return;
            if (!definitions.SequenceEqual(snapshot.Tasks) || !history.SequenceEqual(snapshot.History)
                || !failures.SequenceEqual(snapshot.Failures))
            {
                RenderTasks();
                return;
            }
            foreach (var item in countdowns) item.Text.Text = TaskSummary(item.Task, DateTimeOffset.UtcNow);
        });
    }

    private Button TaskCard(ScheduledAgentTask task, AutomationHistory? last, AutomationFailure? failure, out TextBlock summary)
    {
        bool running = last?.Status == "claimed";
        var icon = SettingsControls.Glyph(RoundedIcons.Repeat);
        icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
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
            var progress = new WebCircularProgress(24, 3, ReducedMotion) { Margin = new Thickness(0, 0, 12, 0) };
            progress.Bind(WebCircularProgress.ForegroundProperty, progress.GetResourceObservable("Primary"));
            actions.Children.Add(progress);
        }
        else
        {
            var toggle = MaterialControls.Switch("TaskEnabled", Get("Run on Schedule"), task.Enabled, value =>
            {
                try
                {
                    if (value && task.RunAt is null && task.Cron.Length == 0) throw new InvalidOperationException(Get("Pick a schedule first."));
                    if (value) ResolveTaskModel(task.Model);
                    _runtime.Automation.SaveTaskEdit(task, task with { Enabled = value }, DateTimeOffset.UtcNow);
                    RenderTasks();
                    return Task.FromResult(value);
                }
                catch (Exception error) { Notice(error.Message); return Task.FromResult(task.Enabled); }
            }, true);
            var more = MaterialControls.IconButton("TaskOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
            more.Click += (_, e) =>
            {
                e.Handled = true;
                OpenMessageMenu(more, [
                    new("TaskRunNow", Get("Run Now"), RoundedIcons.PlayArrow, async () => await RunTaskFromListAsync(task)),
                    new("TaskDelete", Get("Delete Task"), RoundedIcons.Delete, async () => await ConfirmTaskDeleteAsync(task), Destructive: true)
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
        row.Click += (_, _) => EditTask(task);
        return row;
    }

    private void ResolveTaskModel(string model)
    {
        if (_runtime.ReadChatModels(model).Configuration is not { } config || (model.Length > 0 && config.Model != model))
            throw new InvalidOperationException(Get("Select an available model"));
    }

    private async Task RunTaskFromListAsync(ScheduledAgentTask task)
    {
        try
        {
            ResolveTaskModel(task.Model);
            if (await _runtime.RunTaskNowAsync(task.Id) is null) Notice(Get("Running…"));
            RenderTasks();
        }
        catch (Exception error) { Notice(error.Message); }
    }

    private async Task ConfirmTaskDeleteAsync(ScheduledAgentTask task)
    {
        if (!await TaskConfirmAsync("Delete Task", TaskString("Delete “%1$s” and all of its execution history?", task.Name),
            "Delete", "Cancel")) return;
        try { _runtime.Automation.DeleteTask(task.Id); RenderTasks(); }
        catch (Exception failure) { Notice(failure.Message); }
    }

    private async Task<bool> TaskConfirmAsync(string title, string message, string action, string cancelText)
    {
        var dialog = new WebPageDialog(Get(title), ReducedMotion);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = MaterialControls.DialogAction(cancelText, "CancelTaskAction");
        var confirm = MaterialControls.DialogAction(action, "ConfirmTaskAction");
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("confirmed");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, cancel) == "confirmed";
    }
}
