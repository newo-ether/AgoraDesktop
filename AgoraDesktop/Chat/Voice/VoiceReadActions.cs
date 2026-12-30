using System;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

internal sealed class VoiceReadActions(
    ChatSpeechReader reader, MountedMessages mounted, Func<bool> unavailable, Func<bool> reduced,
    Func<long> epoch, Func<string, long, bool> current, Action<StackPanel, StoredMessage> update,
    Func<string, string, string, Button> button)
{
    internal void Refresh(string? id = null)
    {
        if (unavailable()) return;
        if (id != null)
        {
            if (mounted.ActionHosts.TryGetValue(id, out var host) && mounted.Rows.TryGetValue(id, out var message))
                update(host, message.Row);
            return;
        }
        foreach (var pair in mounted.ActionHosts)
            if (mounted.Rows.TryGetValue(pair.Key, out var entry) && entry.Row.Role == StoredMessageRole.Model)
                update(pair.Value, entry.Row);
    }

    internal Button Create(StoredMessage row)
    {
        bool active = reader.MessageId == row.Id;
        var action = button("ReadAloud", UiText.Get(active ? "Stop reading" : "Read aloud"), active ? RoundedIcons.StopCircle : VoiceIcons.VolumeUp);
        if (active)
        {
            action.Bind(Button.ForegroundProperty, action.GetResourceObservable("Primary"));
            if (reader.Loading)
            {
                var spinner = new MaterialCircularProgress(16, 2, reduced());
                spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
                action.Content = spinner;
            }
        }
        var selection = epoch();
        action.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!current(row.ConversationId, selection) || !action.IsEffectivelyEnabled ||
                !mounted.Rows.TryGetValue(row.Id, out var message) || message.Row.Payload.Json != row.Payload.Json) return;
            await reader.ToggleAsync(row.Id, MessageFields.StringValue(row.Payload.Element, "text") ?? "");
        };
        return action;
    }
}
