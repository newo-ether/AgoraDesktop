using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Execution.Sync;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using static AgoraDesktop.PairingVisuals;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal interface IPeerHost : ISettingsSurface, IPeerConversationActions
{
    IClipboard? Clipboard { get; }
    IStorageProvider StorageProvider { get; }
    void PeerHistoryChanged();
    void PeerStatusChanged();
}

// One window owns one transport. Settings navigation replaces only the page.
// Accepted operations finish before the transport or its backing store closes.
internal sealed class PeerWindowSession(DesktopRuntime runtime, IPeerHost host)
{
    internal PeerSyncService? Service { get; private set; }
    internal PeerSettingsPresentation? View { get; private set; }
    internal PeerSettingsActions Actions { get; } = new();
    internal NewChatPolicy Policy => runtime.Store.NewChatSync;
    private string? addressDraft;
    private Task? restoration;
    private Task? closing;

    internal Task RestoreAsync() => restoration ??= Actions.RunAsync(async () =>
    {
        if (host.Closing) return;
        try
        {
            var directory = Path.Combine(runtime.Paths.Root, "peer-sync");
            var service = await Task.Run(() => new PeerSyncService(runtime.Store, directory, runtime));
            if (host.Closing || Actions.Closing)
            {
                await service.DisposeAsync();
                return;
            }
            Service = service;
            runtime.BrowserSync = service;
            service.Changed += host.PeerStatusChanged;
            service.HistoryChanged += host.PeerHistoryChanged;
            host.PeerStatusChanged();
            if (service.Enabled) await service.ResumeAsync();
        }
        catch (Exception) when (!Actions.Closing) { if (!host.Closing) host.Notice(Get("Storage unavailable")); }
    });

    internal Task CloseAsync() => closing ??= DrainAsync();

    private async Task DrainAsync()
    {
        try { await Actions.CloseAsync(); }
        finally
        {
            ClearPage();
            if (Service is { } service)
            {
                Service = null;
                service.Changed -= host.PeerStatusChanged;
                service.HistoryChanged -= host.PeerHistoryChanged;
                try { runtime.BrowserSync = null; }
                finally { await service.DisposeAsync(); }
            }
        }
    }

    internal void ClearPage()
    {
        var old = View;
        View = null;
        old?.Dispose();
    }

    internal void Refresh(Page page)
    {
        if (Actions.Closing || Service is not { } service || !host.IsCurrent(page)) return;
        if (View is not { } view || view.Stage != (service.Paired, service.Enabled, service.Invitation, service.Comparison))
            Render(page);
        else
        {
            if (view.Status != null)
            {
                view.Status.Text = PeerStatusText(service.Status);
                TintPeerLabel(view.Status, service.Status);
            }
            view.RefreshLabels?.Invoke();
        }
    }

    private static string PeerStatusText(string status) => Get(status == "Verify code" ? "Verify Code" : status);

    private static string FirstLanAddress() => LocalAddresses().FirstOrDefault(ValidAddress) ?? "";

    private static bool ValidAddress(string address) =>
        System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !System.Net.IPAddress.IsLoopback(ip) && ip.ToString() == address && ip.GetAddressBytes()[0] is > 0 and < 224 &&
        !address.StartsWith("169.254.", StringComparison.Ordinal);

    internal void Render(Page page)
    {
        if (Actions.Closing || !host.IsCurrent(page)) return;
        var view = new PeerSettingsPresentation(View, page, host, Actions, () => Policy);
        ClearPage();
        View = view;
        page.Body.Children.Clear();
        if (Service is not { } service)
        {
            page.Body.Children.Add(Page.Information("SyncUnavailable", Get("Device Sync"),
                Get("Storage unavailable"), SettingsSymbols.SyncDesktop));
            return;
        }

        var invitation = service.Invitation;
        var comparison = service.Comparison;
        view.Stage = (service.Paired, service.Enabled, invitation, comparison);
        var controls = new List<Control>();
        if (!service.Paired)
        {
            var info = Page.Information("PeerStatus", Environment.MachineName, PeerStatusText(service.Status), SettingsSymbols.SyncDesktop);
            view.Status = info.Child?.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(text => text.Name == "PeerStatusDescription");
            page.Body.Children.Add(Page.Group("Devices", info));
        }
        bool busy = false;
        Task Change(Func<Task> run) => Actions.RunAsync(async () =>
        {
            if (!view.Current || busy) return;
            busy = true;
            try { await run(); }
            catch (SyncRetentionException) when (!Actions.Closing)
            {
                if (view.Current) host.Notice(Get("Save recovered changes and empty Shared Trash before forgetting this device."));
            }
            catch (Exception) when (!Actions.Closing) { if (view.Current) host.Notice(Get("Connection failed")); }
            finally { busy = false; }
            if (view.Current) Render(page);
        });

        Task Forget(string? pair) => Change(async () =>
        {
            var text = pair == null ? "Both devices keep existing chats." :
                "This empties Trash on this device only. Other chats and recovered changes stay on this device.";
            if (!await host.ConfirmAsync("Forget Device?", Get(text), "Forget Device", view.ShowDialogAsync)) return;
            if (pair == null && !service.IdentityUnavailable) return;
            await Task.Run(() => service.Forget(pair));
        });

        if (service.IdentityUnavailable)
        {
            page.Body.Children.Add(Page.Group("Devices", Page.Row("PeerForget", Get("Forget Device"),
                Get("Both devices keep existing chats."), SettingsSymbols.LinkOff, async () => await Forget(null))));
            return;
        }
        if (service.Paired)
        {
            controls.Add(Page.Information("PeerLocal", Environment.MachineName,
                Get("On this device") + " · " + service.Address, SettingsSymbols.SyncDesktop));
            var forget = MaterialControls.IconButton("PeerForget", Get("Forget Device"), SettingsControls.Glyph(SettingsSymbols.LinkOff), 48);
            var device = Policy;
            var confirmedPair = device.Pair;
            forget.Click += async (_, e) =>
            {
                e.Handled = true;
                if (confirmedPair != null) await Forget(confirmedPair);
            };
            var enabled = Page.SwitchAsync("PeerEnabled", $"Android · {service.PhoneTag}", PeerStatusText(service.Status),
                VoiceIcons.PhoneAndroid, () => service.Enabled, () => Change(async () =>
                {
                    var current = Policy;
                    if (current.Pair != device.Pair || current.Generation != device.Generation || current.Enabled != device.Enabled) return;
                    if (device.Enabled) await Task.Run(() => service.Stop(current));
                    else await Task.Run(() => service.ResumeAsync(current));
                }), translate: false, action: forget);
            view.Status = PeerSummary(enabled);
            if (view.Status != null) TintPeerLabel(view.Status, service.Status);
            controls.Add(enabled);
        }
        else if (comparison != null)
        {
            var code = new SelectableTextBlock
            {
                Text = comparison, FontSize = 18, LineHeight = 26, TextWrapping = TextWrapping.Wrap,
                FontFamily = AgoraFontCollection.Code
            };
            controls.Add(Fields.Row("PeerComparison", WebUiIcons.Fingerprint, "Verify Code", code, 8));
            Task Confirm(bool allow) => Change(() =>
            {
                if (service.Comparison == comparison) service.Confirm(allow);
                return Task.CompletedTask;
            });
            controls.Add(Page.Row("PeerApprove", Get("Pair Device"), Get("Only approve if every group matches on both devices."),
                RoundedIcons.Check, async () => await Confirm(true)));
            controls.Add(Page.Row("PeerReject", Get("Cancel"), Get("Cancel this invitation."),
                RoundedIcons.Clear, async () => await Confirm(false)));
        }
        else if (invitation != null)
        {
            controls.Add(Fields.Row("PeerQr", ProxyIcons.Lan, addressDraft ?? service.Address,
                InvitationQr(invitation), 8));
            controls.Add(Page.Row("PeerCopy", Get("Copy Invitation"), Get("Expires in two minutes."),
                RoundedIcons.ContentCopy, async () =>
                {
                    if (!view.Current || service.Invitation != invitation || host.Clipboard == null) return;
                    try { await host.Clipboard.SetTextAsync(invitation); if (view.Current) host.Notice(Get("Copied")); }
                    catch (Exception) { if (view.Current) host.Notice(Get("Storage unavailable")); }
                }));
            controls.Add(Page.Row("PeerCancel", Get("Cancel"), Get("Cancel this invitation."), RoundedIcons.Clear,
                async () => await Change(() => { if (service.Invitation == invitation) service.Stop(); return Task.CompletedTask; })));
        }
        else
        {
            var address = Fields.Input("PeerAddress", addressDraft ?? (string.IsNullOrEmpty(service.Address)
                ? FirstLanAddress() : service.Address));
            address.MaxLength = 15;
            address.TextChanged += (_, _) => { if (view.Current) addressDraft = address.Text; };
            controls.Add(Fields.FieldGroup("PeerInterface", ProxyIcons.Lan, Fields.LabeledInput("Local IPv4 Address", address)));
            controls.Add(Page.Row("PeerInvite", Get("Pair Device"), Get("Use the same private network on both devices."),
                RoundedIcons.Link, async () =>
                {
                    if (!view.Current) return;
                    addressDraft = address.Text?.Trim() ?? "";
                    if (!ValidAddress(addressDraft)) { host.Notice(Get("Connection failed")); return; }
                    await Change(() => service.InviteAsync(addressDraft));
                }));
        }
        page.Body.Children.Add(Page.Group(service.Paired ? "Devices" : "Pair Device", controls.ToArray()));
        if (service.Recovery is { } recovery)
            page.Body.Children.Add(Page.Group("Security", Page.Row("PeerRecovery", Get("Save Recovery Key"),
                Get("Keep this key offline. Never send it to another device."), RoundedIcons.Key,
                async () => { if (view.Current && service.Recovery == recovery) await SaveRecoveryAsync(view, service, recovery); })));
        if (service.Paired)
        {
            var displayed = Policy;
            page.Body.Children.Add(Page.Group("Preferences",
                Page.SwitchAsync("PeerSyncNewChats", "Sync New Chats",
                    "Automatically sync new chats created on this device", SettingsSymbols.SyncDesktop,
                    () => displayed.Automatic, () => Actions.RunAsync(async () =>
                    {
                        if (!view.Current || busy) return;
                        try { await service.SetSyncNewChatsAsync(!displayed.Automatic, displayed); }
                        catch (Exception) when (!Actions.Closing) { if (view.Current) host.Notice(Get("Storage unavailable")); }
                        finally { if (view.Current) displayed = Policy; }
                    }))));
            if (service.Libraries is { } libraries && view.Pair is { } pair)
                page.Body.Children.Add(new PeerLibrarySettings(view, libraries, pair, service.PhoneTag).Build());
            new PeerConversationList(service, view, host, () => runtime.ReadChatCatalog(creationOrder: true)).Render(page);
        }
    }

    private async Task SaveRecoveryAsync(PeerSettingsPresentation view, PeerSyncService service, string recovery)
    {
        try
        {
            if (await host.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = Get("Save Recovery Key"), SuggestedFileName = "agora-recovery.txt" }) is not { } file) return;
            if (!view.Current || service.Recovery != recovery) return;
            await Actions.RunAsync(async () =>
            {
                await using var output = await file.OpenWriteAsync();
                output.SetLength(0);
                await using var writer = new StreamWriter(output);
                await writer.WriteLineAsync(recovery);
            });
        }
        catch (Exception) { if (view.Current) host.Notice(Get("Storage unavailable")); }
    }
}
