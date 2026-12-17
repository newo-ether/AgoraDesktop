using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

/// <summary>Explicit two-device text synchronization. No access to generation or tool execution.</summary>
public sealed class PeerSyncService : IDisposable
{
    private readonly object gate = new();
    private readonly SqliteConversationStore store;
    private readonly string path;
    private PeerProfile? profile;
    private CancellationTokenSource? worker;
    private TaskCompletionSource<bool>? decision;
    private bool disposed;
    private const int Port = 39453;
    public string Status { get; private set; } = "Off";
    public string? Invitation { get; private set; }
    public string? Comparison { get; private set; }
    public string? Recovery { get; private set; }
    public string Address => profile?.Address ?? "";
    public bool Paired => profile?.Roster != null;
    public bool Enabled => worker != null || profile?.Enabled == true;
    public event Action? Changed;
    public event Action? HistoryChanged;

    public PeerSyncService(SqliteConversationStore store, string directory)
    {
        this.store = store;
        path = Path.Combine(directory, "device.v1");
        if (!File.Exists(path)) return;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            profile = JsonSerializer.Deserialize<PeerProfile>(data);
            Check(profile?.Roster != null && profile.PhoneKeys != null);
            Status = Enabled ? "Waiting for phone" : "Paused";
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private void Save(PeerProfile value)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            byte[] encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(true);
            }
            File.Move(path + ".new", path, true);
            profile = value;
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

    private Task UpdateShare(string id, bool share)
    {
        var requested = profile?.Roster ?? throw new InvalidOperationException();
        return Task.Run(() =>
        {
            lock (gate)
            {
                Check(!disposed && profile?.Roster == requested);
                string pair = Hex(Hash(requested));
                if (share) store.ShareSync(pair, id);
                else store.UnshareSync(pair, id);
                if (Enabled) Status = "Some chats pending";
            }
            Changed?.Invoke();
        });
    }

    public Task InviteAsync(string address) => Start(address);
    public Task ResumeAsync() => Start(null);
    private Task Start(string? address)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            {
                Status = "TLS 1.3 required";
                Changed?.Invoke();
                return Task.CompletedTask;
            }
            if (address is null)
            {
                if (profile is null || worker != null) return Task.CompletedTask;
                if (!profile.Enabled) Save(profile with { Enabled = true });
            }
            else
            {
                Check(!Paired && IPAddress.TryParse(address, out var ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork &&
                    ip.GetAddressBytes()[0] is > 0 and < 224 && ip.ToString() == address);
                CancelLocked();
            }
            worker = new CancellationTokenSource();
            var token = worker.Token;
            var current = profile;
            Status = "Connecting";
            _ = Task.Run(() => Listen(address ?? current!.Address, current, token));
        }
        Changed?.Invoke();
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
            if (token.IsCancellationRequested || status == Status) return;
            Status = status;
        }
        Changed?.Invoke();
    }

    private async Task Listen(string host, PeerProfile? current, CancellationToken token)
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
            var receipts = new Dictionary<string, string>();
            Publish(token, "Waiting for phone");
            while (!token.IsCancellationRequested)
            {
                var incoming = server.AcceptTcpClientAsync(token).AsTask();
                if (Status == "Synced" && await Task.WhenAny(incoming, Task.Delay(TimeSpan.FromSeconds(23), token)) != incoming)
                    Publish(token, "Waiting for phone");
                using var client = await incoming;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    await Exchange(client, identity, receipts, deadline.Token);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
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
                CancelLocked();
                Status = failed;
                if (profile != null)
                {
                    profile = profile with { Enabled = false };
                    try { Save(profile); }
                    catch (Exception) { Status = "Storage unavailable"; }
                }
            }
            Changed?.Invoke();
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
        Changed?.Invoke();
        await Write(tls, [7, Decode(created.Genesis)], token);
        await Write(tls, enrollment.Grant, token);
        return enrollment.Profile;
    }

    private async Task Exchange(TcpClient client, PeerIdentity identity, Dictionary<string, string> applied,
        CancellationToken token)
    {
        client.NoDelay = true;
        using var tls = await PeerProtocol.Authenticate(client.GetStream(), identity, false, token);
        var protocol = new PeerProtocol(identity, tls, token);
        string pair = identity.Pair;
        await protocol.AuthenticateSession();
        bool Allowed(string root) => !token.IsCancellationRequested && store.SharedSync(pair).Values.Contains(root);
        bool received = await protocol.ReceiveChats(chat =>
        {
            bool changed;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                changed = store.ApplySync(pair, chat);
            }
            if (changed) HistoryChanged?.Invoke();
            return true;
        }, applied, Allowed);
        token.ThrowIfCancellationRequested();
        var outgoing = store.ExportSync(pair);
        bool sent = await protocol.SendChats(outgoing, Allowed);
        Publish(token, received && sent && outgoing.Count == store.SharedSync(pair).Count ? "Synced" : "Some chats pending");
    }

    private void CancelLocked()
    {
        worker?.Cancel();
        worker?.Dispose();
        worker = null;
        decision?.TrySetCanceled();
        decision = null;
        Invitation = Comparison = Recovery = null;
    }

    public void Stop()
    {
        lock (gate)
        {
            CancelLocked();
            if (profile != null) Save(profile with { Enabled = false });
            Status = Paired ? "Paused" : "Off";
        }
        Changed?.Invoke();
    }

    public void Forget()
    {
        lock (gate)
        {
            CancelLocked();
            if (profile?.Roster is { } roster) store.ForgetSync(Hex(Hash(roster)));
            File.Delete(path);
            profile = null;
            Status = "Off";
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            CancelLocked();
        }
    }
}
