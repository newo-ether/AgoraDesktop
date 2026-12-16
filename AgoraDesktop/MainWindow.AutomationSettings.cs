using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Page = AgoraDesktop.DesktopSettingsPage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void RenderAutomationSettings()
    {
        if (_settingsPage is not { } page || _settingsDestination != "automation") return;
        page.Body.Children.Clear();
        page.Body.Children.Add(Page.Group("Tools", Page.Switch("SettingsAutomationTools", "Access Tasks and Loops",
            "Let the model create and manage tasks or start and stop conversation loops.", RoundedIcons.Repeat,
            () => _runtime.AutomationToolsEnabled, () =>
            {
                try
                {
                    bool next = !_runtime.AutomationToolsEnabled;
                    _runtime.Settings.Update(root => root["automationToolsEnabled"] = next);
                    RefreshContextUsage();
                }
                catch (Exception error) { Notice(error.Message); }
            })));
    }

    private void RenderTasks()
    {
        if (_settingsPage is not { } page || _settingsDestination != "tasks") return;
        page.Body.Children.Clear();
        var tasks = new List<Control>();
        foreach (var task in _runtime.Automation.Tasks)
        {
            var run = SettingsControls.Action(RoundedIcons.PlayArrow, "Run Now");
            run.Name = "TaskRunNow";
            run.Click += async (_, e) =>
            {
                e.Handled = true;
                if (!run.IsEnabled) return;
                run.IsEnabled = false;
                try
                {
                    if (_runtime.ReadChatModels(task.Model).Configuration is not { } config || task.Model != config.Model)
                        throw new InvalidOperationException("Select an available task model first.");
                    if (await _runtime.RunTaskNowAsync(task.Id) is null) Notice("This task is already running.");
                    else if (ReferenceEquals(_settingsPage, page)) RenderTasks();
                }
                catch (Exception failure) { Notice(failure.Message); }
                finally { run.IsEnabled = true; }
            };
            string next = task.Enabled ? task.NextFireAt?.ToLocalTime().ToString("g") ?? "Not scheduled" :
                task.RunAt is null && task.Cron.Length == 0 ? "Manual only" : "Off";
            tasks.Add(Page.Row("SettingsTask", task.Name, next + " · " + task.Model, RoundedIcons.Repeat, () => EditTask(task), run));
        }
        if (tasks.Count == 0) tasks.Add(Page.Empty("SettingsNoTasks", UiText.Get("No tasks"), UiText.Get("Create a task to run a prompt now or on a schedule."), RoundedIcons.Repeat));
        tasks.Add(Page.Add("SettingsAddTask", "Add Task", () => EditTask(null)));
        page.Body.Children.Add(Page.Group("Tasks", tasks.ToArray()));
    }

    private void EditTask(ScheduledAgentTask? original)
    {
        var name = ManagementInput("TaskName", original?.Name);
        var prompt = ManagementInput("TaskPrompt", original?.Prompt, true);
        var system = ManagementInput("TaskSystemPrompt", original?.SystemPrompt, true);
        var cron = ManagementInput("TaskCron", original?.Cron is { Length: > 0 } spec ? spec : "0 9 * * *");
        var once = ManagementInput("TaskRunAt", original?.RunAt?.ToString("o") ?? DateTimeOffset.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm zzz"));
        var zone = ManagementInput("TaskZone", original?.TimeZone ?? TimeZoneInfo.Local.Id);
        bool enabled = original?.Enabled == true;
        int schedule = original?.RunAt is not null ? 1 : string.IsNullOrWhiteSpace(original?.Cron) ? 0 : 2;
        string? model = original?.Model ?? _configuration?.Model ?? _runtime.ReadChatModels(null).Selected?.Reference.Prefixed;
        EditManagement("tasks", original is null ? "Add Task" : "Edit Task", page =>
        {
            var modelHost = new ContentControl();
            void RefreshModel()
            {
                string label = model is null ? "Select Model" : _runtime.ReadChatModels(model).Selected?.Label ?? model;
                modelHost.Content = Page.Row("TaskModel", "Model", label, RoundedIcons.Layers, async () =>
                    await PickSettingsModelAsync("Select Model", model, false, value => { model = value; RefreshModel(); }));
            }
            RefreshModel();
            page.Body.Children.Add(Page.Group("Details", Field("Name", RoundedIcons.Label, name), modelHost,
                Field("Prompt", RoundedIcons.Edit, prompt), Field("System Prompt", RoundedIcons.Psychology, system)));
            var details = new ContentControl();
            DesktopPillTabs? tabs = null;
            void RefreshSchedule()
            {
                var rows = new List<Control>();
                if (schedule == 1) rows.Add(Field("Run At (with UTC offset)", RoundedIcons.Schedule, once));
                if (schedule == 2) rows.Add(Field("Cron", RoundedIcons.Code, cron));
                if (schedule == 2) rows.Add(Field("Time Zone", RoundedIcons.Cloud, zone));
                if (schedule != 0) rows.Add(Page.Switch("TaskEnabled", "Enabled", "Run while Agora is open",
                    RoundedIcons.Timer, () => enabled, () => enabled = !enabled));
                details.Content = rows.Count == 0 ? null : Page.Group("Schedule", rows.ToArray());
                details.IsVisible = rows.Count != 0;
            }
            tabs = new DesktopPillTabs(["Manual", "Once", "Cron"], "TaskSchedule", ReducedMotion, index =>
            {
                if (index == schedule) return;
                foreach (var input in new[] { cron, once, zone })
                    if (input.Parent is Panel old) old.Children.Remove(input);
                schedule = index;
                tabs!.Select(index);
                RefreshSchedule();
            });
            tabs.Select(schedule, false);
            page.Body.Children.Add(Page.Group("Repeat", Page.IconFieldRow("TaskRepeat", RoundedIcons.Repeat, "Schedule", tabs)));
            page.Body.Children.Add(details);
            RefreshSchedule();
            if (original is null) return;
            var log = _runtime.Automation.History.Where(h => h.Kind == "task" && h.SourceId == original.Id)
                .Reverse().Take(50).Select(h => (Control)Page.Empty("TaskHistory", h.StartedAt.ToLocalTime().ToString("g"),
                    h.Status + (string.IsNullOrEmpty(h.Detail) ? "" : " · " + h.Detail), RoundedIcons.History)).ToArray();
            if (log.Length > 0) page.Body.Children.Add(Page.Group("Execution Log", log));
        }, () =>
        {
            if (model is null || _runtime.ReadChatModels(model).Configuration is not { } config)
                throw new InvalidOperationException("Select an available model.");
            var task = new ScheduledAgentTask(original?.Id ?? Guid.NewGuid().ToString("N"), name.Text?.Trim() ?? "", prompt.Text ?? "",
                schedule == 2 ? cron.Text?.Trim() ?? "" : "",
                schedule == 1 ? DateTimeOffset.Parse(once.Text ?? "", CultureInfo.CurrentCulture) : null,
                config.Model, system.Text ?? "", zone.Text?.Trim() ?? "", schedule != 0 && enabled,
                NativePayload: original?.NativePayload);
            _runtime.Automation.SaveTask(task, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }, original is null ? null : () => { _runtime.Automation.DeleteTask(original.Id); return Task.CompletedTask; });
    }
}
