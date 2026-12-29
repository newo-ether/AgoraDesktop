using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

/// <summary>Explicit two-device conversation synchronization. No access to generation or tool execution.</summary>
public sealed partial class PeerSyncService : IDisposable, IAsyncDisposable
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
    private const int Port = 39453;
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
        var encrypted = File.ReadAllBytes(path);
        try
        {
            var data = protection.Unprotect("peer/device.v1", encrypted);
            try
            {
                var restored = JsonSerializer.Deserialize<PeerProfile>(data);
                Check(restored?.Roster != null && restored.PhoneKeys != null);
                profile = restored;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            byte[] encrypted = protection.Protect("peer/device.v1", data, !File.Exists(path));
            using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(true);
            }
            File.Move(path + ".new", path, true);
            profile = value;
            InstallNewChatPolicy();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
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

    private Task UpdateShare(string id, bool share, string? switchPair = null,
        string? displayedPair = null, PeerChatChoice? displayed = null)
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

    public Task InviteAsync(string address) => Start(address);
    public Task ResumeAsync() => Start(null);
    public Task ResumeAsync(NewChatPolicy displayed) => Start(null, displayed);
    private Task Start(string? address, NewChatPolicy? displayed = null)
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
                Check(!Paired && IPAddress.TryParse(address, out var ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork &&
                    ip.GetAddressBytes()[0] is > 0 and < 224 && ip.ToString() == address);
                CancelLocked();
            }
            var current = profile;
            Status = "Connecting";
            listener.Start(token => Listen(address ?? current!.Address, current, token));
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

    private async Task Listen(string host, PeerProfile? current, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await ListenOnce(host, current, token);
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

    private async Task ListenOnce(string host, PeerProfile? current, CancellationToken token)
    {
        string failed = "Connection failed";
        try
        {
            using var server = new TcpListener(IPAddress.Parse(host), Port);
            server.ExclusiveAddressUse = true;
            server.Start(4);
            using var stop = token.Register(server.Stop);
            if (current == null)
            {
                failed = "Pairing failed";
                using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
                expiry.CancelAfter(TimeSpan.FromSeconds(120));
                try { current = await Enroll(server, host, expiry.Token); }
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

    private async Task<PeerProfile> Enroll(TcpListener listener, string host, CancellationToken token)
    {
        var (created, recovery) = PeerIdentity.Create(host);
        using var identity = new PeerIdentity(created);
        var invite = identity.Invitation(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            Invitation = PeerIdentity.Token("agora-pair-v1.", Pack(invite));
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
        var protocol = new PeerProtocol(identity, tls, token, staging, exchange.Report,
            Export, root => store.CanSyncRoot(pair, root) && store.CanReceiveFull(pair, root), inventory,
            root => store.SyncConversationId(pair, root) is { } id && store.ReadGeneratingConversations().Contains(id));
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
            if (outgoing.Length > 0)
            {
                var stamps = store.ReadConversations().ToDictionary(c => c.Id, c => c.DataChangedAt);
                var candidates = outgoing.ToHashSet();
                foreach (var (id, grant) in grants.Active)
                    if (candidates.Contains(grant.Root)) grant.ExportedAt = stamps.GetValueOrDefault(id);
            }
        }
        bool sent = await protocol.SendChats(outgoing, Export, Allowed,
            root =>
            {
                var id = store.SyncConversationId(pair, root);
                if (id is null || store.ReadGeneratingConversations().Contains(id)) return "Some chats pending";
                return "Sync blocked";
            });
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
        lock (gate) return new ValueTask(listener.Pending);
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
}
