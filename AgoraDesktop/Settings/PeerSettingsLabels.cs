using System;
using System.Globalization;
using System.Linq;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class PeerSettingsLabels
{
    public static TextBlock? PeerSummary(Button row) => (row.Content as Control)?.GetVisualDescendants()
        .OfType<TextBlock>().FirstOrDefault(text => text.Name == row.Name + "Description");

    public static string PeerStateLabel(PeerChatDetails? state) => state?.Status switch
    {
        "Paused" when state.DevicePaused => "Device sync paused",
        "Some chats pending" or "Sync blocked" => state.Failure switch
        {
            "sharing" => "Check sharing on the other device",
            "peer" => "The other device could not apply this chat",
            "busy" => "Waiting for generation to finish",
            "media" => "Attachment unavailable",
            "limit" => "Chat exceeds sync limits",
            "unsupported" => "Unsupported chat history",
            _ => state.Status == "Sync blocked" ? state.Status : "Pending"
        },
        null or "" => "Pending",
        _ => state.Status
    };

    public static void TintPeerLabel(TextBlock label, string status, bool highlightSuccess = false)
    {
        string key = status switch
        {
            "Attachment unavailable" or "Chat exceeds sync limits" or "Unsupported chat history" or
            "Update both devices to sync" or
            "Check sharing on the other device" or "The other device could not apply this chat" or
            "Sync blocked" or "Connection failed" or "Storage unavailable" => "Error",
            "Syncing" or "Transferring attachments" or "Connecting" => "Primary",
            "Synced" when highlightSuccess => "Primary",
            _ => "Muted"
        };
        if (label.Tag as string == key) return;
        label.Tag = key;
        label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable(key));
    }

    public static string PeerSubtitle(string status) => status == "Synced"
        ? Get("Full conversation") + " · " + Get(status) : Get(status);

    public static void UpdatePeerSubtitle(Button row, string status)
    {
        if (PeerSummary(row) is not { } label) return;
        label.Text = PeerSubtitle(status);
        TintPeerLabel(label, status);
    }

    public static string PeerTitle(SyncItem item) =>
        string.IsNullOrWhiteSpace(item.Title) ? Get("New Chat") : item.Title;

    public static string ManagedSummary(SyncItem item, PeerSyncService service)
    {
        if (item.Recovery) return item.Preview ?? Get("Save a Local Copy");
        if (item.Evicted) return Get("Reopen on This Device");
        string? detail = item.ClockHold ? Get("Automatic deletion paused. Check device clocks.")
            : item.Deleted > 0 ? Get("Kept until %1$s").Replace("%1$s",
                DateTimeOffset.FromUnixTimeMilliseconds(item.Deleted).AddDays(30).ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : item.OtherTitle;
        return string.Join(" · ", new[] { service.LifecyclePending(item.Root) ? Get("Pending") : null, detail }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }
}
