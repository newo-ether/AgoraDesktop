using System.Runtime.InteropServices;
using System.Text;

namespace Agora.Execution;

public interface IProviderKeyVault
{
    string? Get(string provider);
    void Set(string provider, string? key);
    void Delete(string provider);
}

// Isolated by default. Only the desktop composition root opts into persisted OS credentials.
internal sealed class MemoryProviderKeyVault : IProviderKeyVault
{
    private readonly Dictionary<string, string> entries = new(StringComparer.OrdinalIgnoreCase);
    public string? Get(string provider) => entries.GetValueOrDefault(provider);
    public void Set(string provider, string? key)
    {
        if (string.IsNullOrEmpty(key)) Delete(provider);
        else entries[provider] = key;
    }
    public void Delete(string provider) => entries.Remove(provider);
}

/// <summary>
/// Per-provider API keys live in Windows Credential Manager, DPAPI-encrypted for the current
/// user and never written to settings.json (the settings document deliberately carries no
/// credentials). Each key is a generic credential whose target is <c>AgoraDesktop.Provider.&lt;name&gt;</c>
/// and whose blob is the UTF-8 key. Reads are per provider, so the settings UI can ask "is this
/// provider configured" without enumerating the whole store.
/// </summary>
public sealed class WindowsProviderKeyVault : IProviderKeyVault
{
    private readonly string Prefix;
    public WindowsProviderKeyVault() : this("AgoraDesktop.Provider.") { }
    internal WindowsProviderKeyVault(string prefix) => Prefix = prefix;
    private const int NotFound = 1168;
    private const int Generic = 1;          // CRED_TYPE_GENERIC
    private const int PersistLocal = 2;     // CRED_PERSIST_LOCAL_MACHINE: survives restarts, per user.

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string? TargetName;
        public string? Comment;
        public long LastWritten;            // FILETIME
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string targetName, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string targetName, int type, int flags);

    /// <summary>Stores (or replaces) the key for a provider. An empty or null key deletes the entry.</summary>
    public void Set(string provider, string? key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var target = Prefix + provider;
        if (string.IsNullOrEmpty(key)) { Delete(provider); return; }
        var bytes = Encoding.UTF8.GetBytes(key);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                CredentialBlobSize = bytes.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = PersistLocal,
                UserName = "api"
            };
            if (!CredWriteW(ref credential, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not store the provider key.");
        }
        finally { handle.Free(); }
    }

    /// <summary>Returns the stored key for a provider, or null when it has none.</summary>
    public string? Get(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return null;
        if (!CredReadW(Prefix + provider, Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == NotFound) return null;
            throw new System.ComponentModel.Win32Exception(error, "Could not read the provider key.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlobSize <= 0 || credential.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally { CredFree(pointer); }
    }

    public bool Has(string provider) => Get(provider) is { Length: > 0 };

    /// <summary>Removes the key for a provider. Missing entries are not an error.</summary>
    public void Delete(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return;
        if (CredDeleteW(Prefix + provider, Generic, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != NotFound)
            throw new System.ComponentModel.Win32Exception(error, "Could not remove the provider key.");
    }
}