using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

// The native backends own one notification per chat. Keep unanswered requests ahead
// of generic completions, even when a nonblocking question outlives its turn.
internal sealed class DesktopChatAlerts(DesktopRuntime runtime, IDesktopNotifications native, Func<string, bool> reading)
{
    private sealed record Alert(string Chat, bool Task, string? Request = null, bool Approval = false);
    private readonly Dictionary<string, Alert> displayed = new();
    private readonly HashSet<string> observed = new();
    private readonly Dictionary<string, Alert> waiting = new();

    internal void RefreshPrompts()
    {
        var live = new HashSet<string>();
        void Observe(Alert alert)
        {
            string key = alert.Request!;
            live.Add(key);
            if (!observed.Add(key) || reading(alert.Chat) || runtime.IsVoiceCall(alert.Chat)) return;
            if (alert.Task ? runtime.NotifyTasks : runtime.NotifyReplies) waiting.Add(key, alert);
        }
        if (runtime.ShellConfirmation.Pending is { } approval)
            Observe(new(approval.ConversationId, approval.FromAutomation, "shell:" + approval.Id, true));
        foreach (var set in runtime.Questions.Requests)
            Observe(new(set.ConversationId, set.FromAutomation, "question:" + set.Id));
        observed.IntersectWith(live);
        foreach (string key in waiting.Keys.Where(key => !live.Contains(key)).ToArray()) waiting.Remove(key);
        PresentPrompts();
    }

    private void PresentPrompts()
    {
        foreach (var prompt in displayed.Values.Where(a => a.Request != null && !waiting.ContainsKey(a.Request)).ToArray())
            Remove(prompt.Chat);
        foreach (var group in waiting.Values.GroupBy(a => a.Chat))
        {
            var alert = group.FirstOrDefault(a => a.Approval) ?? group.First();
            if (displayed.GetValueOrDefault(alert.Chat) == alert) continue;
            if (reading(alert.Chat) || runtime.IsVoiceCall(alert.Chat)) { Clear(alert.Chat); continue; }
            displayed[alert.Chat] = alert;
            native.Show(alert.Chat, Get(alert.Approval ? "Waiting for approval" : "Question from Agora"));
        }
    }

    internal void Completed(string chat, bool task, bool completed, bool inCallAtCompletion)
    {
        if (reading(chat)) { Clear(chat); return; }
        if (displayed.GetValueOrDefault(chat)?.Request != null ||
            !runtime.ShouldNotifyCompletion(chat, task, completed, inCallAtCompletion)) return;
        displayed[chat] = new(chat, task);
        native.Show(chat, Get(task ? completed ? "Task completed" : "Task failed" : "Response ready"));
    }

    internal void Mute(bool task)
    {
        foreach (var alert in waiting.Values.Where(a => a.Task == task).ToArray()) waiting.Remove(alert.Request!);
        foreach (var alert in displayed.Values.Where(a => a.Task == task).ToArray()) Remove(alert.Chat);
        PresentPrompts();
    }

    internal void Clear(string chat)
    {
        foreach (var alert in waiting.Values.Where(a => a.Chat == chat).ToArray()) waiting.Remove(alert.Request!);
        Remove(chat);
    }

    internal void Close()
    {
        foreach (var alert in displayed.Values.Where(a => a.Request != null).ToArray()) Remove(alert.Chat);
        waiting.Clear();
        observed.Clear();
    }

    private void Remove(string chat)
    {
        displayed.Remove(chat);
        native.Clear(chat);
    }
}
