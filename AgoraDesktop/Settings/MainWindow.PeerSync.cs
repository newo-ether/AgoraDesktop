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
using Avalonia.VisualTree;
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
    private Action? _refreshPeerLabels;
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
        _refreshPeerLabels = null;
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
        if (_windowClosed || _closingRuntime) return;
        UpdateDrawerSyncLabels();
        if (_peer is not { } service || _settingsDestination != "sync" || _settingsPage is not { } page) return;
        if (_peerStage != (service.Paired, service.Enabled, service.Invitation, service.Comparison))
            RenderPeerSync(page);
        else
        {
            if (_peerStatus != null) _peerStatus.Text = PeerStatusText(service.Status);
            _refreshPeerLabels?.Invoke();
        }
    });

    private void UpdateDrawerSyncLabels()
    {
        foreach (var row in ConversationList.Children.OfType<WebConversationRow>())
            if (row.Tag is string id) row.SetPeerStatus(Get(_peer?.ChatStatus(id) switch
            {
                "Waiting for desktop" or "Waiting for phone" or "Some chats pending" => "Pending",
                "Transferring attachments" or "Connecting" => "Syncing",
                var status => status ?? ""
            }));
    }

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
        _refreshPeerLabels = null;
        if (_peer is not { } service)
        {
            page.Body.Children.Add(Page.Information("SyncUnavailable", Get("Device Sync"),
                Get("Storage unavailable"), SettingsSymbols.Sync));
            return;
        }

        var invitation = service.Invitation;
        var comparison = service.Comparison;
        _peerStage = (service.Paired, service.Enabled, invitation, comparison);
        var controls = new List<Control>();
        if (!service.Paired)
        {
            var info = Page.Information("PeerStatus", Get("Connection"), PeerStatusText(service.Status), SettingsSymbols.Sync);
            _peerStatus = info.Child?.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(text => text.Name == "PeerStatusDescription");
            page.Body.Children.Add(Page.Group("Network", info));
        }
        async Task Change(Func<Task> run)
        {
            if (version != _peerPageVersion) return;
            try { await run(); }
            catch (Exception) { Notice(Get("Connection failed")); }
            if (version == _peerPageVersion && _settingsPage == page) RenderPeerSync(page);
        }

        if (service.Paired)
        {
            var enabled = Page.SwitchAsync("PeerEnabled", "Connection", PeerStatusText(service.Status), SettingsSymbols.Sync,
                () => service.Enabled, () => Change(async () =>
                {
                    if (service.Enabled) service.Stop();
                    else await service.ResumeAsync();
                }));
            _peerStatus = PeerSummary(enabled);
            controls.Add(enabled);
            controls.Add(Page.Information("PeerBoundAddress", Get("Local IPv4 Address"), service.Address, ProxyIcons.Lan));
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
        page.Body.Children.Add(Page.Group(service.Paired ? "Network" : "Pair Device", controls.ToArray()));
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

    private static TextBlock? PeerSummary(Button row) => (row.Content as Control)?.GetVisualDescendants()
        .OfType<TextBlock>().FirstOrDefault(text => text.Name == row.Name + "Description");

    private enum PeerScope { Local, TextOnly, Full }

    private static string PeerSubtitle(PeerSyncService service, string id, PeerScope scope)
    {
        if (scope == PeerScope.Local) return Get("On this device");
        string status = service.ChatStatus(id);
        if (string.IsNullOrEmpty(status) || status == "Some chats pending") status = "Pending";
        return Get(scope == PeerScope.Full ? "Full conversation" : "Text only") + " · " + Get(status);
    }

    private async Task<string?> ReviewPeerShareAsync(string title, PeerScope scope)
    {
        var dialog = new WebPageDialog(Get(scope == PeerScope.Full ? "Stop Sharing?" : "Share Full Conversation?"),
            ReducedMotion, scaleFromCenter: true);
        dialog.Section.Children.OfType<TextBlock>().First().TextWrapping = TextWrapping.Wrap;
        dialog.Section.Children.Add(new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeight.Medium, MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        dialog.Section.Children.Add(WebUiDescription(scope == PeerScope.Full
            ? "Both devices keep existing chats."
            : "Your paired device will receive all current and future branches, including tool calls, results and attachments. These may contain private data."));
        if (scope == PeerScope.TextOnly)
        {
            var warning = WebUiDescription("Enable full sharing on both devices to upgrade this text chat.");
            warning.Margin = new Thickness(0, 8, 0, 0);
            dialog.Section.Children.Add(warning);
        }
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0)
        };
        var cancel = MaterialControls.DialogAction("Cancel", "CancelPeerShare");
        cancel.Click += (_, _) => dialog.Dismiss();
        actions.Children.Add(cancel);
        if (scope != PeerScope.Local)
        {
            var stop = MaterialControls.DialogAction("Stop Sharing", "StopPeerShare");
            stop.Bind(Button.ForegroundProperty, stop.GetResourceObservable("Error"));
            stop.Click += (_, _) => dialog.Dismiss("stop");
            actions.Children.Add(stop);
        }
        if (scope != PeerScope.Full)
        {
            var approve = MaterialControls.DialogAction("Share", "ConfirmPeerShare");
            approve.Click += (_, _) => dialog.Dismiss("share");
            actions.Children.Add(approve);
        }
        dialog.Section.Children.Add(actions);
        return await OpenPageDialogAsync(dialog, cancel);
    }

    private void RenderPeerChatList(Page page, PeerSyncService service, int version)
    {
        var search = new MaterialSearchField("PeerFilter", _peerFilter, "Search conversations...", true, "Clear search");
        AutomationProperties.SetName(search.Input, Get("Search"));
        var list = new WebDrawerList { Name = "PeerChatList", PlacementEnabled = !ReducedMotion };
        var info = Page.Information("PeerSelection", Get("Conversation Sync"),
            Get("Review each chat before sharing. Deletions stay local."), WebUiIcons.Lock);
        page.Body.Children.Add(Page.Group("Conversations", info, search));
        page.Body.Children.Add(list);
        var shared = new HashSet<string>();
        var full = new HashSet<string>();
        var chats = _conversations;
        var busy = new HashSet<string>();
        int generation = 0;
        bool atEnd = false;
        PeerScope Scope(string id) => full.Contains(id) ? PeerScope.Full
            : shared.Contains(id) ? PeerScope.TextOnly : PeerScope.Local;
        async Task Refresh()
        {
            int current = ++generation;
            try
            {
                var result = await Task.Run(() => (Ids: service.Shared().Keys.ToHashSet(),
                    Full: service.FullShared().Keys.ToHashSet(),
                    Chats: _runtime.Store.ReadConversations(creationOrder: true)));
                if (_peerPageVersion != version || current != generation) return;
                shared = result.Ids;
                full = result.Full;
                chats = result.Chats.Where(c => Agora.Storage.SqliteConversationStore.AgentParent(c) == null)
                    .OrderByDescending(c => c.LastUpdated).ToArray();
                Draw();
            }
            catch (Exception) { if (_peerPageVersion == version) Notice(Get("Storage unavailable")); }
        }
        void Draw()
        {
            var query = _peerFilter.Trim();
            var items = chats.Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    c.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            var rows = items.Select((chat, index) =>
            {
                string title = string.IsNullOrWhiteSpace(chat.Title) ? Get("New Chat") : chat.Title;
                var scope = Scope(chat.Id);
                async Task Review()
                {
                    if (version != _peerPageVersion || scope != Scope(chat.Id) || !busy.Add(chat.Id)) return;
                    try
                    {
                        var decision = await ReviewPeerShareAsync(title, scope);
                        if (decision == null || version != _peerPageVersion || scope != Scope(chat.Id)) return;
                        if (decision == "share") await service.ShareAsync(chat.Id);
                        else if (decision == "stop") await service.UnshareAsync(chat.Id);
                        await Refresh();
                    }
                    catch (Exception) { Notice(Get("Could not update sharing. Check that the chat has finished and all files are available.")); }
                    finally { busy.Remove(chat.Id); }
                }
                var corners = Page.GroupCorners(index, items.Length);
                return new WebDrawerEntry($"{chat.Id}:{scope}:{index}:{corners}:{title}", 74, () =>
                {
                    string name = "PeerShare" + index;
                    string subtitle = PeerSubtitle(service, chat.Id, scope);
                    var action = scope == PeerScope.TextOnly
                        ? Page.Row(name, title, subtitle, RoundedIcons.QuestionAnswer, async () => await Review(),
                            new TextBlock { Text = Get("Upgrade"), FontSize = 13, FontWeight = FontWeight.Medium })
                        : Page.SwitchAsync(name, title, subtitle, RoundedIcons.QuestionAnswer,
                            () => shared.Contains(chat.Id), Review, translate: false);
                    action.Tag = chat.Id;
                    action.CornerRadius = corners;
                    if (action.Content is Control content)
                        foreach (var text in content.GetVisualDescendants().OfType<TextBlock>())
                        {
                            text.MaxLines = 1;
                            text.TextTrimming = TextTrimming.CharacterEllipsis;
                        }
                    return new Border { Child = action, Padding = new Thickness(0, 0, 0, 2) };
                });
            }).ToList();
            if (rows.Count == 0)
                rows.Add(new WebDrawerEntry("empty", 74, () => Page.Empty("PeerEmpty", Get("Conversations"),
                    Get("No conversations found"), RoundedIcons.QuestionAnswer)));
            list.SetRows(rows);
            _refreshPeerLabels?.Invoke();
        }
        void ViewportChanged(object? sender, ScrollChangedEventArgs args)
        {
            if (version != _peerPageVersion) return;
            double top = page.Viewport.Offset.Y;
            double height = page.Viewport.Viewport.Height;
            list.SetViewport(Math.Max(0, top - page.Body.Margin.Top - list.Bounds.Y), height);
            bool bottom = top > 0 && top + height >= page.Viewport.Extent.Height - 1;
            if (!atEnd && bottom) _ = Refresh();
            atEnd = bottom;
        }
        page.Viewport.ScrollChanged += ViewportChanged;
        list.DetachedFromVisualTree += (_, _) => page.Viewport.ScrollChanged -= ViewportChanged;
        search.Input.TextChanged += (_, _) => { _peerFilter = search.Input.Text ?? ""; Draw(); };
        _refreshPeerLabels = () =>
        {
            foreach (var container in list.Children.OfType<Border>())
                if (container.Child is Button { Tag: string id } row && PeerSummary(row) is { } label)
                    label.Text = PeerSubtitle(service, id, Scope(id));
        };
        _refreshSharedChats = () => _ = Refresh();
        _ = Refresh();
    }
}
