using System;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal static class PeerDeviceRow
{
    internal static Button Create(PeerSettingsPresentation view, PeerSyncService service, NewChatPolicy device,
        string status, Func<Func<Task>, Task> change, Func<string?, Task> forget, Action<string> edit)
    {
        bool Current() => view.Current && device.Pair != null && view.HasPair(device.Pair);
        void Edit() { if (Current()) edit(device.Pair!); }
        var more = MaterialControls.IconButton("PeerOptions", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
        more.Click += (_, e) =>
        {
            e.Handled = true;
            if (!Current()) return;
            view.Surface.ShowMenu(more, [
                new("PeerEdit", Get("Edit"), RoundedIcons.Edit, Edit),
                new("PeerForget", Get("Disconnect"), SettingsSymbols.LinkOff, async () =>
                {
                    if (Current()) await forget(device.Pair);
                }, Destructive: true)
            ]);
        };
        var toggle = MaterialControls.Switch("PeerToggle", Get(service.Enabled ? "Pause Sync" : "Resume Sync"),
            service.Enabled, async next =>
            {
                if (!Current() || device.Enabled == next) return false;
                await change(async () =>
                {
                    if (!Current()) return;
                    if (next) await Task.Run(() => service.ResumeAsync(device));
                    else await Task.Run(() => service.Stop(device));
                });
                return service.Enabled == next;
            }, fullSize: true);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { toggle, more } };
        var row = DesktopSettingsPage.Row("PeerEnabled", $"Android · {service.PhoneTag}", status,
            VoiceIcons.PhoneAndroid, Edit, actions);
        row.Padding = new Thickness(16, row.Padding.Top, 6, row.Padding.Bottom);
        view.Status = PeerSummary(row);
        if (view.Status != null) TintPeerLabel(view.Status, service.Status);
        return row;
    }
}
