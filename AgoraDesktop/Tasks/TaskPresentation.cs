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

namespace AgoraDesktop;

internal static class TaskPresentation
{
    internal static string TaskDate(DateTimeOffset date) => date.ToLocalTime().ToString("g");
    internal static string TaskString(string key, string value) => Get(key).Replace("%1$s", value);

    internal static string TaskSummary(ScheduledAgentTask task, DateTimeOffset now)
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

    internal static void WhileVisible(Control owner, Action refresh)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { if (owner.IsLoaded) refresh(); };
        owner.AttachedToVisualTree += (_, _) => timer.Start();
        owner.DetachedFromVisualTree += (_, _) => timer.Stop();
    }

    internal static string AutomationFailureLabel(AutomationFailure failure) =>
        $"{Get("Failed")} · {TaskDate(failure.At)} · {failure.Code}";

    internal static void ResolveTaskModel(ITaskWorkspace workspace, TaskModelSelection selection)
    {
        if (workspace.Automation.TaskProviders.Resolve(selection) is not { } model || !workspace.CanRunTask(model))
            throw new InvalidOperationException(Get("Select an available model"));
    }
}
