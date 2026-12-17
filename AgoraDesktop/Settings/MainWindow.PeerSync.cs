using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using Agora.Execution.Sync;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using QRCoder;
using Fields = AgoraDesktop.MaterialFields;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private PeerSyncService? _peer;
    private bool _peerRestoring;
    private string? _peerHost;
    private string _peerFilter = "";
    private int _peerPageVersion;
    private Action? _refreshSharedChats;
    private (bool, bool, string?, string?)? _peerStage;
    private TextBlock? _peerStatus;

    private async Task RestorePeerSyncAsync()
    {
        if (_windowClosed || _closingRuntime || _peer != null || _peerRestoring) return;
        _peerRestoring = true;
        try
        {
            var directory = Path.Combine(_runtime.Paths.Root, "peer-sync");
            var service = await Task.Run(() => new PeerSyncService(_runtime.Store, directory));
            if (_windowClosed || _closingRuntime) { service.Dispose(); return; }
            _peer = service;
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
        if (_peer is not { } service) return;
        _peer = null;
        service.Changed -= PeerStatusChanged;
        service.HistoryChanged -= PeerHistoryChanged;
        service.Dispose();
        ClearPeerSettings();
    }

    private void ClearPeerSettings()
    {
        _peerPageVersion++;
        _peerStage = null;
        _peerStatus = null;
        _refreshSharedChats = null;
        _peerFilter = "";
    }

    private void PeerHistoryChanged()
    {
        OnStoreChanged("");
        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsDestination == "sync") _refreshSharedChats?.Invoke();
        });
    }

    private void PeerStatusChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_peer is not { } service || _settingsDestination != "sync" || _settingsPage is not { } page) return;
        if (_peerStage != (service.Paired, service.Enabled, service.Invitation, service.Comparison))
            RenderPeerSync(page);
        else if (_peerStatus != null) _peerStatus.Text = PeerStatusText(service.Status);
    });

    private static string PeerStatusText(string status) => Get(status == "Verify code" ? "Verify Code" : status);

    private static string FirstLanAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderByDescending(adapter => adapter.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .FirstOrDefault(item => ValidAddress(item.Address.ToString()))?.Address.ToString() ?? "";
        }
        catch (NetworkInformationException) { return ""; }
    }

    private static bool ValidAddress(string address) =>
        System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !System.Net.IPAddress.IsLoopback(ip) && ip.ToString() == address && ip.GetAddressBytes()[0] is > 0 and < 224 &&
        !address.StartsWith("169.254.", StringComparison.Ordinal);

    private void RenderPeerSync(Page page)
    {
        int version = ++_peerPageVersion;
        page.Body.Children.Clear();
        _refreshSharedChats = null;
        if (_peer is not { } service)
        {
            page.Body.Children.Add(Page.Information("SyncUnavailable", Get("Device Sync"),
                Get("Storage unavailable"), SettingsSymbols.Sync));
            return;
        }

        var invitation = service.Invitation;
        var comparison = service.Comparison;
        _peerStage = (service.Paired, service.Enabled, invitation, comparison);
        _peerStatus = WebUiDescription(PeerStatusText(service.Status));
        var controls = new List<Control>
        {
            Fields.Row("PeerStatus", WebUiIcons.Lock, "Device Sync", _peerStatus, 4)
        };
        async Task Change(Func<Task> run)
        {
            if (version != _peerPageVersion) return;
            try { await run(); }
            catch (Exception) { Notice(Get("Connection failed")); }
            if (version == _peerPageVersion && _settingsPage == page) RenderPeerSync(page);
        }

        if (service.Paired)
        {
            controls.Add(Page.SwitchAsync("PeerEnabled", "Device Sync", service.Address, SettingsSymbols.Sync,
                () => service.Enabled, () => Change(async () =>
                {
                    if (service.Enabled) service.Stop();
                    else await service.ResumeAsync();
                })));
            controls.Add(Page.Row("PeerForget", Get("Forget Device"), Get("Both devices keep existing chats."),
                RoundedIcons.Delete, async () =>
                {
                    if (await ConfirmDestructiveActionAsync("Forget Device?", Get("Both devices keep existing chats."),
                        "Forget Device", "Cancel")) await Change(() => { service.Forget(); return Task.CompletedTask; });
                }));
        }
        else if (comparison != null)
        {
            var code = new SelectableTextBlock
            {
                Text = comparison, FontSize = 18, LineHeight = 26, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono")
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
                    if (service.Invitation != invitation || Clipboard == null) return;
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
            address.TextChanged += (_, _) => _peerHost = address.Text;
            controls.Add(Fields.FieldGroup("PeerInterface", ProxyIcons.Lan, Fields.LabeledInput("Local IPv4 Address", address)));
            controls.Add(Page.Row("PeerInvite", Get("Pair Device"), Get("Use the same private network on both devices."),
                RoundedIcons.Link, async () =>
                {
                    _peerHost = address.Text?.Trim() ?? "";
                    if (!ValidAddress(_peerHost)) { Notice(Get("Connection failed")); return; }
                    await Change(() => service.InviteAsync(_peerHost));
                }));
        }
        page.Body.Children.Add(Page.Group("Network", controls.ToArray()));
        if (service.Recovery is { } recovery)
            page.Body.Children.Add(Page.Group("Security", Page.Row("PeerRecovery", Get("Save Recovery Key"),
                Get("Keep this key offline. Never send it to another device."), RoundedIcons.Key,
                async () => await SaveRecoveryAsync(recovery))));
        if (service.Paired) RenderPeerChatList(page, service, version);
    }

    private static Control InvitationQr(string data)
    {
        using var qr = QRCodeGenerator.GenerateQrCode(data, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        using var stream = new MemoryStream(png.GetGraphic(6));
        var bitmap = new Bitmap(stream);
        var image = new Image { Source = bitmap, Width = 264, MaxWidth = 264, Height = 264, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(image, Get("Pair Device"));
        image.DetachedFromVisualTree += (_, _) => bitmap.Dispose();
        return image;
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

    private void RenderPeerChatList(Page page, PeerSyncService service, int version)
    {
        var filter = Fields.Input("PeerFilter", _peerFilter, Get("Search"));
        AutomationProperties.SetName(filter, Get("Search"));
        var list = new StackPanel();
        var rows = new StackPanel { Spacing = 8, Children = { WebUiDescription(
            "Includes current and future text branches. Deletions stay local."), Fields.Outlined(filter) } };
        page.Body.Children.Add(Page.Group("Conversations", Fields.Row("PeerSelection", RoundedIcons.Search, "Search", rows, 6)));
        page.Body.Children.Add(list);
        var shared = new HashSet<string>();
        var chats = _conversations;
        int generation = 0;
        async Task Refresh()
        {
            int current = ++generation;
            try
            {
                var result = await Task.Run(() => (Ids: service.Shared().Keys.ToHashSet(),
                    Chats: _runtime.Store.ReadConversations(creationOrder: true)));
                if (_peerPageVersion != version || current != generation) return;
                shared = result.Ids;
                chats = result.Chats.Where(c => Agora.Storage.SqliteConversationStore.AgentParent(c) == null)
                    .OrderByDescending(c => c.LastUpdated).ToArray();
                Draw();
            }
            catch (Exception) { if (_peerPageVersion == version) Notice(Get("Storage unavailable")); }
        }
        void Draw()
        {
            list.Children.Clear();
            var query = _peerFilter.Trim();
            var items = chats.Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    c.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => shared.Contains(c.Id)).ToArray();
            var visible = new List<Control>();
            foreach (var chat in items.Take(40))
            {
                bool active = shared.Contains(chat.Id);
                string subtitle = chat.Id[..Math.Min(12, chat.Id.Length)];
                var action = Page.SwitchAsync("PeerShare" + visible.Count, string.IsNullOrWhiteSpace(chat.Title)
                    ? Get("New Chat") : chat.Title, subtitle, RoundedIcons.QuestionAnswer, () => shared.Contains(chat.Id), async () =>
                {
                    if (version != _peerPageVersion || active != shared.Contains(chat.Id)) return;
                    try
                    {
                        if (!active) await service.ShareAsync(chat.Id);
                        else await service.UnshareAsync(chat.Id);
                        await Refresh();
                    }
                    catch (Exception) { Notice(Get("Select a finished text chat without attachments or tools.")); }
                }, translate: false);
                visible.Add(action);
            }
            if (items.Length > visible.Count)
                visible.Add(Page.Information("PeerMore", Get("Search"), Get("Search to see more chats."), RoundedIcons.Search));
            if (visible.Count == 0)
                visible.Add(Page.Empty("PeerEmpty", Get("Conversations"), Get("No results"), RoundedIcons.QuestionAnswer));
            list.Children.Add(Page.Group(null, visible.ToArray()));
        }
        filter.TextChanged += (_, _) => { _peerFilter = filter.Text ?? ""; Draw(); };
        _refreshSharedChats = () => _ = Refresh();
        _ = Refresh();
    }
}
