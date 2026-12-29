using System.Collections.Concurrent;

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
    // Speech and provider editors share this vault but use different domain locks.
    private readonly ConcurrentDictionary<string, string> entries = new(StringComparer.OrdinalIgnoreCase);
    public string? Get(string provider) => entries.TryGetValue(provider, out var value) ? value : null;
    public void Set(string provider, string? key)
    {
        if (string.IsNullOrEmpty(key)) Delete(provider);
        else entries[provider] = key;
    }
    public void Delete(string provider) => entries.TryRemove(provider, out _);
}

// Only a vault created by the desktop opts into the operating system's account,
// proxy and Web UI scopes. Temporary runtimes never load the user's keyring.
public interface ISystemProviderKeyVault : IProviderKeyVault { }

internal interface IRecordProtection
{
    byte[] Protect(string purpose, byte[] plain, bool create);
    byte[] Unprotect(string purpose, byte[] stored);
}

public sealed partial class DesktopRuntime
{
    internal IRecordProtection LocalProtection => ExecutionPlatform.Current.Protection(vault is ISystemProviderKeyVault);
}
