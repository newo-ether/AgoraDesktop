using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static AgoraDesktop.PairingVisuals;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.PeerSettingsLabels;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private PeerSyncService? _peer;
    private bool _peerRestoring;
    private string? _peerHost;
    private PeerSettingsPresentation? _peerPage;
    private readonly PeerSettingsActions _peerSettingsActions = new();
    internal Task PendingPeerSettingsActions => _peerSettingsActions.Pending;

    private async Task RestorePeerSyncAsync()
    {
        if (_windowClosed || _closingRuntime || _peer != null || _peerRestoring) return;
        _peerRestoring = true;
        try
        {
            var directory = Path.Combine(_runtime.Paths.Root, "peer-sync");
            var service = await Task.Run(() => new PeerSyncService(_runtime.Store, directory, _runtime));
            if (_windowClosed || _closingRuntime) { service.Dispose(); return; }
            _peer = service;
            _runtime.BrowserSync = service;
            service.Changed += PeerStatusChanged;
            service.HistoryChanged += PeerHistoryChanged;
            PeerStatusChanged();
            if (service.Enabled) await service.ResumeAsync();
        }
        catch (Exception) { if (!_windowClosed && !_closingRuntime) Notice(Get("Storage unavailable")); }
        finally { _peerRestoring = false; }
    }

    private void DisposePeerSync()
    {
        ClearPeerSettings();
        if (_peer is not { } service) return;
        _peer = null;
        _runtime.BrowserSync = null;
        service.Changed -= PeerStatusChanged;
        service.HistoryChanged -= PeerHistoryChanged;
        service.Dispose();
    }

    private void ClearPeerSettings()
    {
        var old = _peerPage;
        _peerPage = null;
        old?.Dispose();
    }

    private void PeerHistoryChanged()
    {
        OnStoreChanged("");
        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsDestination == "sync") _peerPage?.RefreshChats?.Invoke();
        });
    }

    private void PeerStatusChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed || _closingRuntime) return;
        UpdateDrawerSyncLabels();
        if (_peer is not { } service || _settingsDestination != "sync" || _settingsPage is not { } page) return;
        if (_peerPage is not { } view || view.Stage != (service.Paired, service.Enabled, service.Invitation, service.Comparison))
            RenderPeerSync(page);
        else
        {
            if (view.Status != null)
            {
                view.Status.Text = PeerStatusText(service.Status);
                TintPeerLabel(view.Status, service.Status);
            }
            view.RefreshLabels?.Invoke();
        }
    });

    private void UpdateDrawerSyncLabels()
    {
        foreach (var row in ConversationList.Children.OfType<WebConversationRow>())
            if (row.Tag is string id)
                row.SetPeerStatus(_peer?.Details(id) is { } state ? PeerStateLabel(state) : "");
    }

    private static string PeerStatusText(string status) => Get(status == "Verify code" ? "Verify Code" : status);

    private static string FirstLanAddress() => LocalAddresses().FirstOrDefault(ValidAddress) ?? "";

    private static bool ValidAddress(string address) =>
        System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !System.Net.IPAddress.IsLoopback(ip) && ip.ToString() == address && ip.GetAddressBytes()[0] is > 0 and < 224 &&
        !address.StartsWith("169.254.", StringComparison.Ordinal);

    private void RenderPeerSync(Page page)
    {
        var view = new PeerSettingsPresentation(_peerPage, page, this, _peerSettingsActions, () => _runtime.Store.NewChatSync);
        ClearPeerSettings();
        _peerPage = view;
        page.Body.Children.Clear();
        if (_peer is not { } service)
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
        async Task Change(Func<Task> run)
        {
            if (!view.Current) return;
            try { await run(); }
            catch (Agora.Storage.SyncRetentionException)
            {
                Notice(Get("Save recovered changes and empty Shared Trash before forgetting this device."));
            }
            catch (Exception) { Notice(Get("Connection failed")); }
            if (view.Current && _settingsPage == page) RenderPeerSync(page);
        }

        if (service.IdentityUnavailable)
        {
            page.Body.Children.Add(Page.Group("Devices", Page.Row("PeerForget", Get("Forget Device"),
                Get("Both devices keep existing chats."), SettingsSymbols.LinkOff, async () =>
                {
                    if (await ConfirmDestructiveActionAsync("Forget Device?", Get("Both devices keep existing chats."),
                        "Forget Device", "Cancel") && service.IdentityUnavailable)
                        await Change(() => Task.Run(service.Forget));
                })));
            return;
        }
        if (service.Paired)
        {
            controls.Add(Page.Information("PeerLocal", Environment.MachineName,
                Get("On this device") + " · " + service.Address, SettingsSymbols.SyncDesktop));
            var forget = MaterialControls.IconButton("PeerForget", Get("Forget Device"), SettingsControls.Glyph(SettingsSymbols.LinkOff), 48);
            var confirmedPair = view.Pair;
            forget.Click += async (_, e) =>
            {
                e.Handled = true;
                if (confirmedPair != null && await ConfirmDestructiveActionAsync("Forget Device?",
                    Get("This empties Trash on this device only. Other chats and recovered changes stay on this device."),
                    "Forget Device", "Cancel")) await Change(() => Task.Run(() => service.Forget(confirmedPair)));
            };
            var enabled = Page.SwitchAsync("PeerEnabled", $"Android · {service.PhoneTag}", PeerStatusText(service.Status),
                VoiceIcons.PhoneAndroid, () => service.Enabled, () => Change(async () =>
                {
                    if (service.Enabled) service.Stop();
                    else await service.ResumeAsync();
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
            controls.Add(Fields.Row("PeerQr", ProxyIcons.Lan, _peerHost ?? service.Address,
                InvitationQr(invitation), 8));
            controls.Add(Page.Row("PeerCopy", Get("Copy Invitation"), Get("Expires in two minutes."),
                RoundedIcons.ContentCopy, async () =>
                {
                    if (!view.Current || service.Invitation != invitation || Clipboard == null) return;
                    try { await Clipboard.SetTextAsync(invitation); Notice(Get("Copied")); }
                    catch (Exception) { Notice(Get("Storage unavailable")); }
                }));
            controls.Add(Page.Row("PeerCancel", Get("Cancel"), Get("Cancel this invitation."), RoundedIcons.Clear,
                async () => await Change(() => { service.Stop(); return Task.CompletedTask; })));
        }
        else
        {
            var address = Fields.Input("PeerAddress", _peerHost ?? (string.IsNullOrEmpty(service.Address)
                ? FirstLanAddress() : service.Address));
            address.MaxLength = 15;
            address.TextChanged += (_, _) => { if (view.Current) _peerHost = address.Text; };
            controls.Add(Fields.FieldGroup("PeerInterface", ProxyIcons.Lan, Fields.LabeledInput("Local IPv4 Address", address)));
            controls.Add(Page.Row("PeerInvite", Get("Pair Device"), Get("Use the same private network on both devices."),
                RoundedIcons.Link, async () =>
                {
                    if (!view.Current) return;
                    _peerHost = address.Text?.Trim() ?? "";
                    if (!ValidAddress(_peerHost)) { Notice(Get("Connection failed")); return; }
                    await Change(() => service.InviteAsync(_peerHost));
                }));
        }
        page.Body.Children.Add(Page.Group(service.Paired ? "Devices" : "Pair Device", controls.ToArray()));
        if (service.Recovery is { } recovery)
            page.Body.Children.Add(Page.Group("Security", Page.Row("PeerRecovery", Get("Save Recovery Key"),
                Get("Keep this key offline. Never send it to another device."), RoundedIcons.Key,
                async () => await SaveRecoveryAsync(recovery))));
        if (service.Paired)
        {
            page.Body.Children.Add(Page.Group("Preferences",
                Page.SwitchAsync("PeerSyncNewChats", "Sync New Chats",
                    "Automatically sync new chats created on this device", SettingsSymbols.SyncDesktop,
                    () => service.SyncNewChats, async () =>
                    {
                        if (!view.Current) return;
                        try { await service.SetSyncNewChatsAsync(!service.SyncNewChats); }
                        catch (Exception) { Notice(Get("Storage unavailable")); }
                    })));
            if (service.Libraries is { } libraries && view.Pair is { } pair)
                page.Body.Children.Add(new PeerLibrarySettings(view, libraries, pair, service.PhoneTag).Build());
            new PeerConversationList(service, view, this, () => _runtime.ReadChatCatalog(creationOrder: true)).Render(page);
        }
    }

    private async Task SaveRecoveryAsync(string recovery)
    {
        try
        {
            if (await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = Get("Save Recovery Key"), SuggestedFileName = "agora-recovery.txt" }) is not { } file) return;
            await using var output = await file.OpenWriteAsync();
            output.SetLength(0);
            await using var writer = new StreamWriter(output);
            await writer.WriteLineAsync(recovery);
        }
        catch (Exception) { Notice(Get("Storage unavailable")); }
    }

    // Compose LibraryCategoryRow: the action starts at the headline, below the
    // description. The category switch keeps its own hit target and position.
}
