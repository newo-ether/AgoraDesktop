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
using Avalonia.Controls.Primitives;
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
    private PeerSettingsPresentation? _peerPage;
    private readonly PeerSettingsActions _peerSettingsActions = new();
    internal Task PendingPeerSettingsActions => _peerSettingsActions.Pending;

    private Task<string?> ShowPeerLibraryDialogAsync(WebPageDialog dialog, Control focus) =>
        _peerSettingsActions.ShowAsync(dialog, () => OpenPageDialogAsync(dialog, focus));

    private bool IsPeerPage(PeerSettingsPresentation view) =>
        _peerPage == view && !_windowClosed && !_closingRuntime;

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

    private static string[] LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderByDescending(adapter => adapter.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(item => item.Address.ToString()).Distinct().ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    private static bool ValidAddress(string address) =>
        System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !System.Net.IPAddress.IsLoopback(ip) && ip.ToString() == address && ip.GetAddressBytes()[0] is > 0 and < 224 &&
        !address.StartsWith("169.254.", StringComparison.Ordinal);

    private void RenderPeerSync(Page page)
    {
        var view = new PeerSettingsPresentation(_peerPage);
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
            if (!IsPeerPage(view)) return;
            try { await run(); }
            catch (Agora.Storage.SyncRetentionException)
            {
                Notice(Get("Save recovered changes and empty Shared Trash before forgetting this device."));
            }
            catch (Exception) { Notice(Get("Connection failed")); }
            if (IsPeerPage(view) && _settingsPage == page) RenderPeerSync(page);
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
            var confirmedPair = _runtime.Store.NewChatSync.Pair;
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
                    if (!IsPeerPage(view) || service.Invitation != invitation || Clipboard == null) return;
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
            address.TextChanged += (_, _) => { if (IsPeerPage(view)) _peerHost = address.Text; };
            controls.Add(Fields.FieldGroup("PeerInterface", ProxyIcons.Lan, Fields.LabeledInput("Local IPv4 Address", address)));
            controls.Add(Page.Row("PeerInvite", Get("Pair Device"), Get("Use the same private network on both devices."),
                RoundedIcons.Link, async () =>
                {
                    if (!IsPeerPage(view)) return;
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
                        if (!IsPeerPage(view)) return;
                        try { await service.SetSyncNewChatsAsync(!service.SyncNewChats); }
                        catch (Exception) { Notice(Get("Storage unavailable")); }
                    })));
            if (service.Libraries is { } libraries && _runtime.Store.NewChatSync.Pair is { } pair)
            {
                var rows = new List<Control>();
                string[] labels = ["System Prompts", "Skills", "Saved Memories", "Active Memory"];
                string[] icons = [RoundedIcons.Psychology, RoundedIcons.Extension, RoundedIcons.Description, RoundedIcons.Memory];
                foreach (int kind in Enumerable.Range(1, 4))
                {
                    string label = Get(labels[kind - 1]);
                    var toggle = new ToggleButton
                    {
                        Name = "Library" + kind, Classes = { "materialSwitch" }, Padding = default,
                        Content = new MaterialSwitch(), MinHeight = 32, CornerRadius = new CornerRadius(16),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationProperties.SetName(toggle, label);
                    bool selected = false, busy = false, pending = false;
                    int revision = 0;
                    var reviewButton = LibraryReviewAction(kind, label);
                    var row = Page.Row("LibraryRow" + kind, label, Get("This device only"),
                        icons[kind - 1], () => { }, toggle, tonal: false);
                    var padding = row.Padding;
                    var category = new Border
                    {
                        ClipToBounds = true,
                        Child = new StackPanel { Children = { row, reviewButton } }
                    };
                    category.Bind(Border.BackgroundProperty, category.GetResourceObservable("Tonal1"));
                    reviewButton.Click += async (_, e) =>
                    {
                        e.Handled = true;
                        await Activate(true, explicitReview: true);
                    };
                    row.Click += async (_, _) => await Activate(true);
                    bool SameTarget() => _peerPage == view && _peer == service && pair == _runtime.Store.NewChatSync.Pair;
                    bool Current() => !_windowClosed && !_closingRuntime && row.IsLoaded && SameTarget();
                    async Task RefreshStatus()
                    {
                        int request = ++revision;
                        int status;
                        try { status = await Task.Run(() => libraries.Status(pair, kind)); }
                        catch (Exception) { status = 4; }
                        if (!Current() || request != revision) return;
                        selected = status != 0;
                        pending = status == 3;
                        row.Padding = pending ? new Thickness(padding.Left, padding.Top, padding.Right, 0) : padding;
                        reviewButton.IsVisible = pending;
                        toggle.IsChecked = selected;
                        if (PeerSummary(row) is { } summary)
                            summary.Text = Get(status switch
                            {
                                0 => "This device only",
                                1 => "Waiting for the other device",
                                2 => "Shared with paired device",
                                3 => "Changes need your review",
                                _ => "Storage unavailable"
                            });
                    }
                    view.ObserveLibrary(row, Current, () => busy ? Task.CompletedTask : _peerSettingsActions.RunAsync(RefreshStatus));
                    MaterialControls.BindSwitch(toggle, () => selected, () => Activate(false));
                    rows.Add(category);

                    Task Activate(bool allowReview, bool explicitReview = false) =>
                        _peerSettingsActions.RunAsync(() => ActivateCore(allowReview, explicitReview));

                    async Task ActivateCore(bool allowReview, bool explicitReview)
                    {
                        if (!Current() || busy) return;
                        busy = true;
                        bool reviewing = explicitReview || allowReview && pending;
                        try
                        {
                            await RefreshStatus();
                            if (!Current()) return;
                            if (reviewing || allowReview && pending)
                            {
                                var review = await Task.Run(() => libraries.Review(pair, kind));
                                if (!Current()) return;
                                if (review != null) await ReviewVersion(review);
                                else Notice(Get("No pending conflicts"));
                                return;
                            }
                            string message = Get("Stop syncing this category? Both devices keep their copies.");
                            if (!selected)
                            {
                                var (count, bytes) = await Task.Run(() => libraries.Preview(kind));
                                message = Get("Share with %1$s after approval on both devices? This includes %2$d local items (%3$d bytes), future edits by you and tools even in private chats, and confirmed deletions. Changes to selected prompts or Active Memory can affect future model requests. Both devices need the updated app.")
                                    .Replace("%1$s", $"Android · {service.PhoneTag}")
                                    .Replace("%2$d", count.ToString()).Replace("%3$d", bytes.ToString())
                                    + "\n\n" + Get("Sync resumes automatically whenever both switches are on.");
                            }
                            bool enable = !selected;
                            if (Current() && await ConfirmDestructiveActionAsync(label, message, enable ? "Share" : "Stop Sync",
                                    "Cancel", ShowPeerLibraryDialogAsync) && SameTarget())
                                await Task.Run(() => libraries.Set(pair, kind, enable));
                        }
                        catch (Exception) when (!_closingRuntime) { if (Current()) Notice(Get("Storage unavailable")); }
                        finally
                        {
                            if (Current()) await RefreshStatus();
                            busy = false;
                        }
                    }

                    async Task ReviewVersion(LibraryReview first)
                    {
                        LibraryReview? review = first;
                        bool stale = false;
                        while (review != null && Current())
                        {
                            var dialog = new LibraryReviewDialog(review, kind, label, $"Android · {service.PhoneTag}",
                                ReducedMotion, stale);
                            var result = await ShowPeerLibraryDialogAsync(dialog, dialog);
                            if (result == null || !SameTarget()) return;
                            stale = false;
                            if (result == "save" && dialog.Choice is { } choice)
                            {
                                var name = dialog.Rename;
                                if (await Task.Run(() => libraries.Resolve(pair, kind, review, choice.Ref, name))) return;
                                stale = true;
                            }
                            if (!Current()) return;
                            int index = dialog.RequestedIndex;
                            review = await Task.Run(() => libraries.Review(pair, kind, index));
                        }
                    }
                }
                page.Body.Children.Add(Page.Group("Libraries", rows.ToArray()));
            }
            RenderPeerChatList(page, service, view);
        }
    }

    private static Image InvitationQr(string data)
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

    // Compose LibraryCategoryRow: the action starts at the headline, below the
    // description. The category switch keeps its own hit target and position.
    private static Button LibraryReviewAction(int kind, string label)
    {
        var arrow = new WebIcon { Data = StreamGeometry.Parse(RoundedIcons.ArrowUpward), Width = 18, Height = 18,
            RenderTransform = new RotateTransform(Language == "ar" ? -90 : 90) };
        var caption = new TextBlock { Text = Get("Review"), FontSize = 14, LineHeight = 20,
            LetterSpacing = .1, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        var action = new MaterialButton
        {
            Name = "ReviewLibrary" + kind, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(56, 4, 16, 16), Padding = new Thickness(16, 8),
            MinHeight = 40, MinWidth = 58, CornerRadius = new CornerRadius(20),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { caption, arrow } }
        };
        action.Bind(BackgroundProperty, action.GetResourceObservable("Selection"));
        action.Bind(ForegroundProperty, action.GetResourceObservable("OnSelection"));
        AutomationProperties.SetName(action, Get("Review") + " · " + label);
        return action;
    }

    private static TextBlock? PeerSummary(Button row) => (row.Content as Control)?.GetVisualDescendants()
        .OfType<TextBlock>().FirstOrDefault(text => text.Name == row.Name + "Description");

    private enum PeerScope { Local, Full }

    private static string PeerStateLabel(PeerChatDetails? state) => state?.Status switch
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

    private static void TintPeerLabel(TextBlock label, string status, bool highlightSuccess = false)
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

    private static string PeerSubtitle(string status) => status == "Synced"
        ? Get("Full conversation") + " · " + Get(status) : Get(status);

    private static void UpdatePeerSubtitle(Button row, string status)
    {
        if (PeerSummary(row) is not { } label) return;
        label.Text = PeerSubtitle(status);
        TintPeerLabel(label, status);
    }

    private void RenderPeerChatList(Page page, PeerSyncService service, PeerSettingsPresentation view)
    {
        var managed = new StackPanel { Spacing = 24, IsVisible = false };
        page.Body.Children.Add(managed);
        var search = new MaterialSearchField("PeerFilter", view.Filter, "Search conversations...", true, "Clear search");
        AutomationProperties.SetName(search.Input, Get("Search"));
        var list = new WebDrawerList { Name = "PeerChatList", PlacementEnabled = !ReducedMotion };
        var group = Page.Group("Conversations", search, list);
        page.Body.Children.Add(group);
        var shared = new HashSet<string>();
        var pair = _runtime.Store.NewChatSync.Pair;
        Agora.Storage.StoredConversation[]? chats = null;
        var busy = new HashSet<string>();
        int generation = 0;
        bool sharedOnly = pair != null && view.SharedOnlyPair == pair;
        var filter = new MaterialSelectionPill(Get("Shared only"), ReducedMotion)
        {
            Name = "PeerSharedOnly", IsEnabled = false, MinHeight = 34,
            Margin = new Thickness(0, 4, 8, 8), HorizontalAlignment = HorizontalAlignment.Right
        };
        filter.SetSelected(sharedOnly);
        filter.Click += (_, _) =>
        {
            if (!IsPeerPage(view) || chats == null) return;
            sharedOnly = !sharedOnly;
            view.SharedOnlyPair = sharedOnly ? pair : null;
            filter.SetSelected(sharedOnly);
            filter.IsEnabled = sharedOnly || chats.Any(c => shared.Contains(c.Id));
            Draw();
        };
        var heading = (TextBlock)group.Children[0];
        heading.TextWrapping = TextWrapping.Wrap;
        group.Children.RemoveAt(0);
        DockPanel.SetDock(filter, Dock.Right);
        group.Children.Insert(0, new DockPanel { Children = { filter, heading } });
        bool atEnd = false;
        bool Checked(string id) => service.Details(id)?.ChatEnabled == true;
        PeerScope Scope(string id) => shared.Contains(id) ? PeerScope.Full : PeerScope.Local;
        string Status(string id) => shared.Contains(id) ? PeerStateLabel(service.Details(id)) : "On this device";
        async Task Refresh()
        {
            if (!IsPeerPage(view)) return;
            int current = ++generation;
            bool Latest() => IsPeerPage(view) && current == generation && _runtime.Store.NewChatSync.Pair == pair;
            try
            {
                if (pair == null || _runtime.Store.NewChatSync.Pair != pair) return;
                var result = await Task.Run(() => (Ids: service.Shared().Keys.ToHashSet(),
                    Chats: _runtime.ReadChatCatalog(creationOrder: true)));
                if (!Latest()) return;
                var records = await service.ManagedChatsAsync(pair);
                if (!Latest()) return;
                RenderManagedGroups(managed, service, pair, records, view);
                shared = result.Ids;
                chats = result.Chats.Where(c => Agora.Storage.SqliteConversationStore.AgentParent(c) == null)
                    .OrderByDescending(c => c.LastUpdated).ToArray();
                int count = chats.Count(c => shared.Contains(c.Id));
                filter.SetLabel(Get("Shared only") + " · " + count);
                filter.IsEnabled = count != 0 || sharedOnly;
                Draw();
            }
            catch (Exception) { if (Latest()) Notice(Get("Storage unavailable")); }
        }
        void Draw()
        {
            if (!IsPeerPage(view) || chats == null) return;
            var query = view.Filter.Trim();
            var items = chats.Where(c => (!sharedOnly || shared.Contains(c.Id)) &&
                (c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                 c.Id.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
            var rows = items.Select((chat, index) =>
            {
                string title = string.IsNullOrWhiteSpace(chat.Title) ? Get("New Chat") : chat.Title;
                var scope = Scope(chat.Id);
                bool enabled = Checked(chat.Id);
                Task ToggleShare() => _peerSettingsActions.RunAsync(ChangeShare);
                async Task ChangeShare()
                {
                    if (!IsPeerPage(view) || pair != _runtime.Store.NewChatSync.Pair ||
                        pair == null || scope != Scope(chat.Id) || enabled != Checked(chat.Id) || !busy.Add(chat.Id)) return;
                    try
                    {
                        view.RefreshLabels?.Invoke();
                        await service.SetChatSyncAsync(pair, chat.Id, !enabled);
                        await Refresh();
                    }
                    catch (Exception) { if (IsPeerPage(view)) Notice(Get("Could not update sharing. Check that the chat has finished and all files are available.")); }
                    finally
                    {
                        busy.Remove(chat.Id);
                        if (IsPeerPage(view)) view.RefreshLabels?.Invoke();
                    }
                }
                var corners = Page.GroupCorners(index + 1, items.Length + 1);
                return new WebDrawerEntry($"{chat.Id}:{scope}:{enabled}:{index}:{corners}:{title}", 74, () =>
                {
                    string name = "PeerShare" + index;
                    string status = Status(chat.Id);
                    Button? details = null;
                    if (scope == PeerScope.Full)
                    {
                        var info = SettingsControls.Glyph(RoundedIcons.Info);
                        info.Opacity = 0.65;
                        details = MaterialControls.IconButton(name + "Details", Get("Sync Details"), info, 44);
                        details.Click += async (_, e) =>
                        {
                            e.Handled = true;
                            if (IsPeerPage(view) && pair == _runtime.Store.NewChatSync.Pair)
                                await ShowPeerDetailsAsync(service, chat.Id);
                        };
                    }
                    // The visible value and the action refer to the same catalog
                    // revision. A remount during a write inherits its busy state.
                    var action = Page.SwitchAsync(name, title, PeerSubtitle(status), SettingsSymbols.ChatBubbleOutline,
                            () => enabled, ToggleShare, translate: false, action: details, iconColor: "Muted");
                    action.IsEnabled = !busy.Contains(chat.Id);
                    action.Tag = chat.Id;
                    UpdatePeerSubtitle(action, status);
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
                rows.Add(new WebDrawerEntry("empty", 74, () =>
                {
                    var empty = Page.Empty("PeerEmpty", Get("Conversations"), Get("No conversations found"),
                        SettingsSymbols.ChatBubbleOutline, iconColor: "Muted");
                    empty.CornerRadius = Page.GroupCorners(1, 2);
                    return empty;
                }));
            list.SetRows(rows);
            view.RefreshLabels?.Invoke();
        }
        void ViewportChanged(object? sender, ScrollChangedEventArgs args)
        {
            if (!IsPeerPage(view)) return;
            double top = page.Viewport.Offset.Y;
            double height = page.Viewport.Viewport.Height;
            list.SetViewport(Math.Max(0, top - page.Body.Margin.Top - group.Bounds.Y - list.Bounds.Y), height);
            bool bottom = top > 0 && top + height >= page.Viewport.Extent.Height - 1;
            if (!atEnd && bottom) _ = Refresh();
            atEnd = bottom;
        }
        page.Viewport.ScrollChanged += ViewportChanged;
        list.DetachedFromVisualTree += (_, _) => page.Viewport.ScrollChanged -= ViewportChanged;
        search.Input.TextChanged += (_, _) =>
        {
            if (!IsPeerPage(view)) return;
            view.Filter = search.Input.Text ?? "";
            Draw();
        };
        view.RefreshLabels = () =>
        {
            foreach (var container in list.Children.OfType<Border>())
                if (container.Child is Button { Tag: string id } row)
                {
                    row.IsEnabled = !busy.Contains(id);
                    UpdatePeerSubtitle(row, Status(id));
                }
        };
        view.RefreshChats = () => _ = Refresh();
        _ = Refresh();
    }
}
