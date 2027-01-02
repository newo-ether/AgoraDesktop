using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

/// <summary>Explicit two-device conversation synchronization. No access to generation or tool execution.</summary>
public sealed class PeerSyncService : IDisposable, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly SqliteConversationStore store;
    private readonly string path;
    private readonly IRecordProtection protection;
    private volatile PeerProfile? profile;
    private readonly PeerListener listener = new();
    private readonly PeerGrantCatalog grants;
    private TaskCompletionSource<bool>? decision;
    private volatile bool disposed;

    public string Status { get; private set; } = "Off";
    public string? Invitation { get; private set; }
    public string? Comparison { get; private set; }
    public string? Recovery { get; private set; }
    public string Address => profile?.Address ?? "";
    // Match the short device ID displayed locally on Android, without exchanging hostnames.
    public string? PhoneTag => profile?.PhoneKeys is { } keys
        ? Convert.ToHexString(PeerIdentity.Device(ArrayOf(Decode(keys), 3)), 0, 4) : null;
    public bool Paired => profile?.Roster != null;
    public bool IdentityUnavailable { get; private set; }
    public bool Enabled => listener.Running || profile?.Enabled == true;
    public event Action? Changed;
    internal event Action<Exception>? ExchangeFailed;
    public event Action? HistoryChanged;

    internal AnswerTransfers? Answers { get; }
    public LibraryGrants? Libraries { get; internal set; }
    public PeerSyncService(SqliteConversationStore store, string directory, DesktopRuntime? runtime = null)
    {
        this.store = store;
        protection = runtime?.LocalProtection ?? ExecutionPlatform.Current.Protection(true);
        path = Path.Combine(directory, "device.v1");
        if (runtime != null)
            Answers = runtime.MarkdownMedia.Transfers = new(store, runtime.Paths.Root, () =>
                !disposed && Enabled && profile?.Roster is { } roster ? Hex(Hash(roster)) : null);
        grants = new PeerGrantCatalog(store, Answers);
        string libraryPath = Path.Combine(directory, "libraries");
        if (runtime != null) Libraries = runtime.InstructionGrants = new(libraryPath, new LibraryNative(runtime, libraryPath));
        if (!File.Exists(path))
        {
            store.Changed += OnHistoryWritten;
            return;
        }
        try
        {
            profile = PeerProfileFile.Load(path, protection);
            Status = Enabled ? "Waiting for phone" : "Paused";
        }
        catch (Exception e) when (e is CryptographicException or JsonException or InvalidDataException)
        {
            // Preserve the profile and hidden history until the owner explicitly forgets it.
            IdentityUnavailable = true;
            Status = "Storage unavailable";
            store.Changed += OnHistoryWritten;
            return;
        }
        string pair = Hex(Hash(profile!.Roster!));
        if (Libraries?.Upgraded(pair) == true) Libraries.Restore(profile);
        InstallNewChatPolicy();
        store.IncludeSharedHistory(pair);
        lifePending = store.ReadSyncStates(pair).Keys.ToHashSet();
        grants.Refresh(pair);
        NotifyChanged();
        store.Changed += OnHistoryWritten;
    }

    private void Save(PeerProfile value)
    {
        PeerProfileFile.Save(path, protection, value);
        profile = value;
        InstallNewChatPolicy();
    }

    public IReadOnlyDictionary<string, string> Shared()
    {
        lock (gate)
            return profile?.Roster is { } roster ? store.SharedSync(Hex(Hash(roster))) : new Dictionary<string, string>();
    }

    public Task ShareAsync(string conversationId) => UpdateShare(conversationId, true);
    public Task UnshareAsync(string conversationId) => UpdateShare(conversationId, false);

    public Task SetChatSyncAsync(string pair, string id, bool enabled) =>
        UpdateShare(id, enabled, pair);

    public Task ChangeChatAsync(string pair, PeerChatChoice displayed, bool drawer = false) =>
        UpdateShare(displayed.Id, drawer ? displayed.Root == null : !displayed.Enabled,
            drawer ? null : pair, pair, displayed);

    // A remote consent is scoped to one connection, pairing and grant revision.
    // Revalidate it inside the same critical section as native grant changes.
    internal Task ChangeChatAsync(string pair, PeerChatChoice displayed, bool start, Action authorize) =>
        UpdateShare(displayed.Id, start, start ? pair : null, pair, displayed, authorize);

    private Task UpdateShare(string id, bool share, string? switchPair = null,
        string? displayedPair = null, PeerChatChoice? displayed = null, Action? authorize = null)
    {
        var requested = profile?.Roster ?? throw new InvalidOperationException();
        return Task.Run(() =>
        {
            lock (gate)
            {
                Check(!disposed && profile?.Roster == requested);
                string pair = Hex(Hash(requested));
                Check(switchPair == null || switchPair == pair);
                var previous = store.ActiveSyncRoot(pair, id);
                if (displayed is { } choice &&
                    (pair != displayedPair || choice.Root != previous || choice != grants.CurrentChoice(id)))
                    throw new SyncScopeChangedException();
                authorize?.Invoke();
                if (switchPair != null && previous is { } root)
                {
                    store.SetSyncPaused(pair, id, !share);
                    delivery.Invalidate(root);
                    lifePending.Add(root);
                }
                else if (share) store.ShareSync(pair, id, full: true);
                else if (switchPair != null) return;
                else store.UnshareSync(pair, id);
                if (!share && previous != null) Answers?.Revoke(previous);
                grants.Refresh(pair);
                if (share) grants.MarkDirty(id);
                if (Status == "Synced") Status = "Some chats pending";
            }
            NotifyChanged();
        });
    }

    private readonly PeerRouteWindow candidate = new();
    internal PeerTunnel? TunnelBridge { init => candidate.Bridge = value; }
    private string? TunnelAddress;
    public string? Target => profile?.Target;

    public static bool ValidBinding(string bind, string target) => PeerTarget.ValidBinding(bind, target);
    public void CancelRoute()
    {
        lock (gate)
        {
            if (candidate.Committing) return;
            candidate.Stop();
            if (Paired) Invitation = null;
        }
        NotifyChanged();
    }

    public Task ChangeRouteAsync(string bind, string target, string pair)
    {
        lock (gate)
        {
            Check(!disposed && Paired && profile!.Enabled && listener.Running && pair == Hex(Hash(profile.Roster!)));
            candidate.Start(profile!, bind, target, TunnelAddress, gate, code =>
            {
                Invitation = code;
                if (code == null) Status = "Connection failed";
            }, NotifyChanged, CommitRoute);
        }
        return Task.CompletedTask;
    }

    private async Task CommitRoute(PeerRoute change, Func<Task> acknowledge)
    {
        PeerProfile staged;
        lock (gate)
        {
            staged = candidate.Begin(change, profile ?? throw Bad());
            try { Save(staged); }
            catch { candidate.Finish(); Invitation = null; throw; }
        }
        bool delivered = false;
        try { await acknowledge(); delivered = true; }
        finally
        {
            lock (gate)
            {
                Invitation = null;
                candidate.Finish();
                if (profile?.Rollback == staged.Rollback && profile != null)
                {
                    Save(delivered ? profile with { Rollback = null } : PeerProfileFile.Recover(profile));
                    if (delivered && !disposed && profile.Enabled && staged.Rollback!.Address != change.Bind)
                    {
                        listener.Stop();
                        var next = profile;
                        var release = candidate.Pending;
                        listener.Start(async token => { await release; await Listen(next.Address, next, token); });
                    }
                }
            }
            NotifyChanged();
        }
    }

    public Task InviteAsync(string address, string? target = null) => Start(address, target: target);
    public Task ResumeAsync() => Start(null);
    public Task ResumeAsync(NewChatPolicy displayed) => Start(null, displayed);
    private Task Start(string? address, NewChatPolicy? displayed = null, string? target = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (displayed != null && !ReferenceEquals(store.NewChatSync, displayed)) throw new SyncScopeChangedException();
            Check(!IdentityUnavailable);
            if (!ExecutionPlatform.Current.SupportsPeerTls)
            {
                Status = "TLS 1.3 required";
                NotifyChanged();
                return Task.CompletedTask;
            }
            if (address is null)
            {
                if (profile is null || listener.Running) return Task.CompletedTask;
                if (!profile.Enabled) Save(profile with { Enabled = true });
            }
            else
            {
                Check(!Paired);
                if (address != "Tailcat")
                {
                    address = PeerTarget.Parse(address, true).Text;
                    target = string.IsNullOrEmpty(target) ? null : PeerTarget.Parse(target).Text;
                }
                else Check(string.IsNullOrEmpty(target));
                CancelLocked();
            }
            var current = profile;
            Status = "Connecting";
            listener.Start(token => Listen(address ?? current!.Address, current, token, target));
        }
        NotifyChanged();
        return Task.CompletedTask;
    }

    public void Confirm(bool approve)
    {
        lock (gate) decision?.TrySetResult(approve);
    }

    private void Publish(CancellationToken token, string status)
    {
        lock (gate)
        {
            // Two reconnect attempts can both fail after publishing progress for individual chats.
            if (token.IsCancellationRequested || (status == Status && status != "Connection failed")) return;
            Status = status;
            if (status is "Connection failed" or "Waiting for phone")
                foreach (var item in grants.Active.Values) item.Dirty();
        }
        NotifyChanged();
    }

    private async Task Listen(string host, PeerProfile? current, CancellationToken token, string? target = null)
    {
        while (!token.IsCancellationRequested)
        {
            await ListenOnce(host, current, token, target);
            if (token.IsCancellationRequested) return;
            lock (gate)
            {
                if (token.IsCancellationRequested || profile?.Enabled != true) return;
                current = profile;
            }
            // An unavailable interface is temporary. Keep authorized drafts and retry the same address.
            try { await Task.Delay(TimeSpan.FromSeconds(15), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ListenOnce(string host, PeerProfile? current, CancellationToken token, string? target = null)
    {
        string failed = "Connection failed";
        try
        {
            if (host == "Tailcat" && current is { Tunnel: null }) throw new InvalidDataException();
            using var server = await PeerEndpoint.Open(host, current?.Tunnel, token, candidate.Bridge);
            lock (gate) { token.ThrowIfCancellationRequested(); TunnelAddress = server.Address; }
            if (current == null)
            {
                failed = "Pairing failed";
                using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
                expiry.CancelAfter(TimeSpan.FromSeconds(120));
                try { current = await Enroll(server, host, expiry.Token, target); }
                catch (OperationCanceledException) { failed = "Pairing expired"; throw; }
            }
            using var identity = new PeerIdentity(current);
            var inventory = new PeerInventory();
            Publish(token, "Waiting for phone");
            while (!token.IsCancellationRequested)
            {
                var incoming = server.AcceptTcpClientAsync(token).AsTask();
                if (Status is "Synced" or "Some chats pending" && await Task.WhenAny(incoming, Task.Delay(TimeSpan.FromSeconds(23), token)) != incoming)
                    Publish(token, "Waiting for phone");
                using var client = await incoming;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(120));
                try
                {
                    await Exchange(client, identity, inventory, deadline.Token);
                }
                catch (PeerUpgradeRequired) { Publish(token, "Update both devices to sync"); }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    ExchangeFailed?.Invoke(ex);
                    Publish(token, "Connection failed");
                    await Task.Delay(300, token);
                }
            }
        }
        catch (Exception)
        {
            lock (gate)
            {
                if (token.IsCancellationRequested) return;
                if (profile == null) CancelLocked();
                else foreach (var item in grants.Active.Values) item.Dirty();
                Status = profile == null ? failed : "Connection failed";
            }
            NotifyChanged();
        }
    }

    private async Task<PeerProfile> Enroll(PeerEndpoint listener, string host, CancellationToken token, string? target)
    {
        var (created, recovery) = PeerIdentity.Create(host);
        created = created with { Tunnel = listener.Profile, Target = target };
        using var identity = new PeerIdentity(created);
        var invite = identity.Invitation(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120, listener.Address);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            Invitation = PeerIdentity.Token("agora-pair-v" + invite[0] + ".", Pack(invite));
            Recovery = recovery;
        }
        Publish(token, "Waiting for phone");
        using var client = await listener.AcceptTcpClientAsync(token);
        using var tls = await PeerProtocol.Authenticate(client.GetStream(), identity, true, token);
        var enrollment = identity.Join(invite, await Read(tls, token));
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            Invitation = null;
            Comparison = enrollment.Comparison;
            decision = approval;
        }
        Publish(token, "Verify code");
        Check(await approval.Task.WaitAsync(token));
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            Check(DateTimeOffset.UtcNow.ToUnixTimeSeconds() < Number(invite[4]));
            Save(enrollment.Profile);
            Comparison = Recovery = null;
            decision = null;
        }
        NotifyChanged();
        await Write(tls, [7, Decode(created.Genesis)], token);
        await Write(tls, enrollment.Grant, token);
        return enrollment.Profile;
    }

    private async Task Exchange(TcpClient client, PeerIdentity identity, PeerInventory inventory,
        CancellationToken token)
    {
        client.NoDelay = true;
        using var tls = await PeerProtocol.Authenticate(client.GetStream(), identity, false, token, Answers != null);
        if (tls.NegotiatedApplicationProtocol == PeerRoute.Protocol)
        {
            await candidate.Confirm(tls, identity, false, token, CommitRoute);
            return;
        }
        string pair = identity.Pair;
        var staging = Path.Combine(Path.GetDirectoryName(path)!, "incoming", pair);
        var exchange = new ExchangeState(this, token);
        Agora.Runtime.Sync.SyncChat? Export(string root)
        {
            string? reason = null;
            var tree = store.ExportSyncRoot(pair, root, code => reason = code, allowPendingMedia: true);
            exchange.RecordExport(root, tree, reason);
            return tree;
        }
        var proofs = store.SyncProofs;
        var protocol = new PeerProtocol(identity, tls, token, staging, exchange.Report,
            Export, root => store.CanSyncRoot(pair, root) && store.CanReceiveFull(pair, root), inventory,
            root => proofs.GenerationActive(pair, root) == true, new ReopenProof(proofs, pair));
        var transcript = await protocol.AuthenticateSession(Libraries != null, Libraries?.Upgraded(pair) == true);
        if (transcript != null) Libraries!.Negotiated(pair);
        bool metadata = await ExchangeLifecycle(protocol, pair, inventory, token);
        bool Allowed(string root) => !token.IsCancellationRequested && store.SyncConversationId(pair, root) != null;
        inventory.Prune(store.SharedSync(pair).Values);
        bool received = await protocol.ReceiveChats(chat =>
        {
            bool changed;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!store.CanSyncRoot(pair, chat.Root)) return false;
                changed = store.ApplySync(pair, chat, allowPendingMedia: true);
            }
            if (changed) HistoryChanged?.Invoke();
            return true;
        }, inventory.Receipts, Allowed);
        token.ThrowIfCancellationRequested();
        string[] outgoing;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            grants.Refresh(pair);
            outgoing = exchange.Pending();
        }
        bool sent = await protocol.SendChats(outgoing, Export, Allowed,
            root => proofs.GenerationActive(pair, root) == false ? "Sync blocked" : "Some chats pending");
        if (transcript != null) await new LibraryExchange(identity, tls, Libraries!, transcript, token).Exchange();
        if (Answers != null && tls.NegotiatedApplicationProtocol == new System.Net.Security.SslApplicationProtocol("agora-peer/1+media"))
            await protocol.ExchangeAnswers(Answers);
        else if (Answers != null)
            foreach (var item in Answers.Page()) item.Done.TrySetResult(null);
        exchange.Finish(metadata && received && sent);
        NotifyChanged();
    }

    private void CancelLocked()
    {
        candidate.Stop();
        delivery = new();
        foreach (var item in grants.Active.Values) item.Dirty();
        listener.Stop();
        Answers?.Revoke();
        decision?.TrySetCanceled();
        decision = null;
        Invitation = Comparison = Recovery = null;
    }

    public void Stop() => Stop(null);

    public void Stop(NewChatPolicy? displayed)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (displayed != null && !ReferenceEquals(store.NewChatSync, displayed)) throw new SyncScopeChangedException();
            if (profile is { Enabled: true })
                Save(profile with { Enabled = false, DraftGeneration = checked(profile.DraftGeneration + 1) });
            CancelLocked();
            Status = Paired ? "Paused" : "Off";
        }
        NotifyChanged();
    }

    public void Forget() => Forget(null);

    public void Forget(string? confirmedPair)
    {
        bool recovered;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            recovered = IdentityUnavailable;
            if (confirmedPair != null)
                Check(profile?.Roster is { } current && Hex(Hash(current)) == confirmedPair);
            if (recovered) store.ForgetLostSyncIdentity();
            if (profile?.Roster is { } roster)
            {
                string pair = Hex(Hash(roster));
                Libraries?.Forget(pair);
                store.ForgetSync(pair, clearLocalTrash: confirmedPair != null);
                PeerProtocol.PruneIncoming(Path.Combine(Path.GetDirectoryName(path)!, "incoming", pair));
            }
            CancelLocked();
            File.Delete(path);
            IdentityUnavailable = false;
            profile = null;
            InstallNewChatPolicy();
            grants.Clear();
            lifePending.Clear();
            Status = "Off";
        }
        if (recovered || confirmedPair != null) HistoryChanged?.Invoke();
        NotifyChanged();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        lock (gate) return new ValueTask(Task.WhenAll(listener.Pending, candidate.Pending));
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            store.Changed -= OnHistoryWritten;
            disposed = true;
            CancelLocked();
            InstallNewChatPolicy();
        }
    }

    private PeerLifeDelivery delivery = new();
    private HashSet<string> lifePending = new();

    public bool LifecyclePending(string root)
    {
        lock (gate) return lifePending.Contains(root);
    }

    public Task<IReadOnlyList<SyncItem>> ManagedChatsAsync(string pair) => Task.Run(() =>
    {
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            return store.ListSyncItems(pair);
        }
    });

    public Task EmptyTrashAsync(string pair, IReadOnlyList<SyncItem> items) => Task.Run(() =>
    {
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            store.EmptySyncTrash(pair, items);
            foreach (var item in items)
            {
                Answers?.Revoke(item.Root);
                delivery.Invalidate(item.Root);
                lifePending.Add(item.Root);
            }
            if (Status == "Synced") Status = "Some chats pending";
        }
        HistoryChanged?.Invoke();
        NotifyChanged();
    });

    public Task<string?> ManageAsync(string pair, SyncItem expected, PeerAction action) => Task.Run(() =>
    {
        string? created = null;
        lock (gate)
        {
            Check(!disposed && profile?.Roster is { } roster && Hex(Hash(roster)) == pair);
            var item = store.ListSyncItems(pair).Single(x => x.Root == expected.Root && x.Id == expected.Id);
            Check(item == expected && item.Id.Length != 0);
            string id = item.Id;
            switch (action)
            {
                case PeerAction.Pause:
                case PeerAction.Resume:
                    store.SetSyncPaused(pair, id, action == PeerAction.Pause);
                    break;
                case PeerAction.Remove:
                    var chat = store.ReadChatHeader(id) ?? throw new InvalidOperationException();
                    store.EvictSync(pair, id, chat.DataChangedAt);
                    break;
                case PeerAction.Reopen: store.ReopenSync(pair, id); break;
                case PeerAction.Copy:
                case PeerAction.Recover: created = store.SaveSyncCopy(pair, id); break;
                case PeerAction.Trash: store.TrashSync(pair, id); break;
                case PeerAction.Restore: created = store.RestoreSync(pair, id); break;
                case PeerAction.Purge: store.PurgeSync(pair, id); break;
                case PeerAction.Alternate:
                case PeerAction.Keep:
                    Check(item.OtherTitle != null);
                    store.ResolveSyncTitle(pair, id, action == PeerAction.Keep ? item.Title : item.OtherTitle!);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
            if (action is not (PeerAction.Copy or PeerAction.Recover))
            {
                if (action is PeerAction.Pause or PeerAction.Remove or PeerAction.Trash or PeerAction.Purge)
                    Answers?.Revoke(item.Root);
                delivery.Invalidate(item.Root);
                lifePending.Add(item.Root);
                grants.MarkDirty(id);
                if (Status == "Synced") Status = "Some chats pending";
            }
            grants.Refresh(pair);
        }
        HistoryChanged?.Invoke();
        NotifyChanged();
        return created;
    });

    private async Task<bool> ExchangeLifecycle(PeerProtocol protocol, string pair, PeerInventory inventory,
        CancellationToken token)
    {
        bool changed = false;
        await protocol.ReceiveLife((root, json) =>
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!store.ApplySyncState(pair, root, json)) return;
                changed = true;
                inventory.Receipts.Remove(root);
            }
        }, root =>
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                grants.Active.Values.FirstOrDefault(x => x.Root == root)?.Dirty();
                delivery.Invalidate(root);
            }
        });
        IReadOnlyDictionary<string, string> states;
        PeerLifeDelivery session;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            session = delivery;
            states = store.ReadSyncStates(pair);
            lifePending = states.Where(x => !session.Confirmed(x.Key, x.Value)).Select(x => x.Key).ToHashSet();
        }
        if (changed) HistoryChanged?.Invoke();
        var reopen = store.ReopeningSyncRoots(pair);
        foreach (var root in reopen) inventory.Receipts.Remove(root);
        bool complete = await protocol.SendLife(session, states, reopen,
            root => !token.IsCancellationRequested && store.CanSendSyncState(pair, root, states[root]));
        bool acknowledged;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            acknowledged = lifePending.RemoveWhere(root => states.TryGetValue(root, out var value) &&
                session.Confirmed(root, value)) > 0;
        }
        if (acknowledged) HistoryChanged?.Invoke();
        return complete;
    }

    public bool SyncNewChats => profile?.SyncNewChats == true;

    private void InstallNewChatPolicy()
    {
        var current = !disposed && profile?.Roster != null ? profile : null;
        store.ConfigureNewChatSync(current == null ? new NewChatPolicy(null, null, false, false)
            : new NewChatPolicy(Hex(Hash(current.Roster!)), "Android · " + PhoneTag,
                current.Enabled, current.SyncNewChats, current.DraftGeneration));
    }

    public Task SetSyncNewChatsAsync(bool enabled) => SetSyncNewChatsAsync(enabled, null);

    public Task SetSyncNewChatsAsync(bool enabled, NewChatPolicy? displayed)
    {
        var recipient = profile?.Roster ?? throw new InvalidOperationException();
        return Task.Run(() =>
        {
            lock (gate)
            {
                Check(!disposed && profile?.Roster == recipient);
                if (displayed != null && !ReferenceEquals(displayed, store.NewChatSync))
                    throw new SyncScopeChangedException();
                Save(profile! with { SyncNewChats = enabled });
            }
            NotifyChanged();
        });
    }

    public PeerChatDetails? Details(string id) => grants.Details(id);

    public PeerChatChoice ChatChoice(string id) =>
        grants.DisplayedChoice(id);

    // Desktop is the listener. Retry invalidates this receipt for the next authenticated exchange.
    public void Retry(string id) => RetryCore(id, null, null);

    internal bool Retry(PeerChatChoice displayed, Action authorize) =>
        RetryCore(displayed.Id, displayed, authorize);

    private bool RetryCore(string id, PeerChatChoice? displayed, Action? authorize)
    {
        lock (gate)
        {
            if (disposed || !Enabled || !grants.Active.TryGetValue(id, out var grant) || grant.Paused ||
                grant.State != "Sync blocked" || grant.Failure == "busy" || Details(id)?.CanRetry != true ||
                displayed is { } expected && grants.CurrentChoice(id) != expected) return false;
            authorize?.Invoke();
            grant.Dirty();
            if (Status == "Synced") Status = "Some chats pending";
        }
        NotifyChanged();
        return true;
    }

    public string ChatStatus(string conversationId) => Details(conversationId)?.Status ?? "";

    private void NotifyChanged()
    {
        lock (gate) grants.Publish(Status, Enabled, lifePending);
        Changed?.Invoke();
    }

    private void OnHistoryWritten(string id)
    {
        lock (gate)
        {
            if (disposed || profile?.Roster is not { } roster) return;
            string pair = Hex(Hash(roster));
            if (!grants.HistoryWritten(pair, id)) return;
            if (Status == "Synced") Status = "Some chats pending";
        }
        NotifyChanged();
    }

    // Do not let a late receipt mark a newer local edit as delivered.
    private sealed class ExchangeState(PeerSyncService service, CancellationToken token)
    {
        private readonly Dictionary<string, long> versions = new();
        private readonly HashSet<string> rejected = new();

        public string[] Pending()
        {
            foreach (var item in service.grants.Active.Values)
                if (!item.Paused && (item.Confirmed == 0 || Environment.TickCount64 - item.Confirmed > 300000))
                    versions[item.Root] = item.Version;
            return versions.Keys.ToArray();
        }

        public void RecordExport(string root, Agora.Runtime.Sync.SyncChat? tree, string? reason)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                var item = service.grants.Active.Values.FirstOrDefault(x => x.Root == root);
                if (item == null || versions.TryGetValue(root, out var version) && item.Version != version) return;
                if (reason != null || !rejected.Contains(root)) item.Failure = reason;
                item.Files = tree?.Blobs?.Count;
                item.Bytes = tree?.Blobs?.Sum(blob => blob.Size);
            }
        }

        public void Report(string root, string status)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                var item = service.grants.Active.Values.FirstOrDefault(x => x.Root == root);
                if (item == null || versions.TryGetValue(root, out var sentVersion) && item.Version != sentVersion) return;
                var reason = status switch
                {
                    "Peer not sharing" => "sharing",
                    "Peer rejected" => "peer",
                    "Generation active" => "busy",
                    "Missing attachment" => "media",
                    "History limit" => "limit",
                    "Unsupported history" => "unsupported",
                    _ => null
                };
                if (status == "Sync blocked" || reason != null)
                {
                    if (!rejected.Add(root)) return;
                    if (reason != null) item.Failure = reason;
                    status = reason == "busy" ? "Some chats pending" : "Sync blocked";
                    item.Confirmed = 0;
                }
                else if (rejected.Contains(root)) return;
                if (status == "Received")
                {
                    if (item.State is "Transferring attachments" or "Syncing")
                        item.State = item.Confirmed == 0 ? "Some chats pending" : "Synced";
                    else return;
                }
                else if (status == "Synced")
                {
                    if (!versions.ContainsKey(root)) return;
                    item.Confirmed = Environment.TickCount64;
                    item.LastSynced = DateTimeOffset.UtcNow;
                    item.Failure = null;
                    item.State = status;
                }
                else item.State = status;
            }
            service.NotifyChanged();
        }

        public void Finish(bool success)
        {
            lock (service.gate)
            {
                token.ThrowIfCancellationRequested();
                service.Status = success && service.lifePending.Count == 0 &&
                    service.grants.Active.Values.All(x => x.Paused || x.State == "Synced")
                    ? "Synced" : "Some chats pending";
            }
        }
    }
}
