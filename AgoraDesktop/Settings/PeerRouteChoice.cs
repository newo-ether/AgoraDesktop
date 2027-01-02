using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using Avalonia.Controls;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class PeerRouteChoice
{
    internal string? Draft { get; set; }
    internal string? Target;
    internal string? EditingPair { get; private set; }

    internal void EndEdit(PeerSyncService? service, string? currentPair)
    {
        if (EditingPair is not { } owner) return;
        EditingPair = null;
        Draft = Target = null;
        Tailcat = false;
        if (owner == currentPair && service is { Paired: true, Invitation: not null }) service.CancelRoute();
    }

    internal void Edit(string pair, string bind, string? target)
    {
        EditingPair = pair;
        Tailcat = bind == "Tailcat";
        Draft = Tailcat ? null : bind;
        Target = target == bind ? "" : target;
    }

    internal bool Tailcat { get; private set; }

    internal TextBox Address(string saved, Func<string> firstLan, Func<bool> current)
    {
        var field = MaterialFields.Input("PeerAddress", Draft ?? (string.IsNullOrEmpty(saved) || saved == "Tailcat"
            ? firstLan() : saved));
        field.MaxLength = 64;
        field.TextChanged += (_, _) => { if (current()) Draft = field.Text; };
        return field;
    }

    internal Control Selector(ISettingsSurface host, Func<bool> current, Action render)
    {
        var modes = new DesktopPillTabs([Get("IP / Domain"), "Tailcat"], "PeerRoute", host.ReducedMotion, i =>
        {
            if (!current() || Tailcat == (i == 1)) return;
            Tailcat = i == 1;
            render();
        });
        modes.Select(Tailcat ? 1 : 0, false);
        return MaterialFields.Row("PeerTransport", ShellDeviceIcons.SwapHoriz, Get("Connection Method"), modes, 10);
    }

    internal void AddEditor(List<Control> controls, PeerSettingsPresentation view, PeerSyncService service,
        Func<string> firstLan, Action render, Func<Func<Task>, Task> change)
    {
        var host = view.Surface;
        var policy = view.Policy;
        var editing = policy.Pair;
        controls.Add(Selector(host, () => view.Current, () => render()));
        var address = Address(service.Address, firstLan, () => view.Current);
        var target = Fields.Input("PeerTarget", Target);
        target.MaxLength = 261;
        target.TextChanged += (_, _) => { if (view.Current) Target = target.Text; };
        if (!Tailcat)
        {
            controls.Add(Fields.FieldGroup("PeerInterface", ProxyIcons.Lan, Fields.LabeledInput("Local IP and Port", address)));
            controls.Add(Fields.FieldGroup("PeerDestination", RoundedIcons.Link, Fields.LabeledInput("Phone Target (Optional)", target)));
        }
        if (service.Paired && !service.Enabled)
        {
            controls.Add(Page.Row("PeerPaused", Get("Resume Sync"), Get("Device sync paused"), VoiceIcons.PhoneAndroid,
                async () =>
                {
                    if (view.Current && view.HasPair(editing) && !service.Enabled)
                        await change(() => service.ResumeAsync(policy));
                }));
            return;
        }
        controls.Add(Page.Row("PeerInvite", Get(service.Paired ? "Change Connection" : "Pair Device"), Get("Expires in two minutes."),
            RoundedIcons.Link, async () =>
            {
                if (!view.Current || !view.HasPair(editing)) return;
                Draft = address.Text?.Trim() ?? "";
                var bind = Tailcat ? "Tailcat" : Draft;
                var remote = Tailcat ? "" : target.Text?.Trim() ?? "";
                if (!PeerSyncService.ValidBinding(bind, remote) || !Tailcat && bind == "Tailcat")
                {
                    host.Notice(Get("Connection failed"));
                    return;
                }
                await change(() => editing == null ? service.InviteAsync(bind, remote) : service.ChangeRouteAsync(bind, remote, editing));
            }));
    }
}
