namespace Agora.Execution;

// The UI can operate on one selected account, without enumerating or
// addressing other credentials in the same keyring.
public interface ICredentialEdit : IDisposable
{
    bool HasValue { get; }
    string? Reveal();
    bool TrySave(string value);
}

internal sealed class CredentialVault(bool system, string prefix, bool trim = false)
{
    private readonly object gate = new();
    private IProviderKeyVault? vault;
    private IProviderKeyVault Vault => vault ??= system
        ? ExecutionPlatform.Current.CreateVault(prefix) : new MemoryProviderKeyVault();
    private readonly Dictionary<string, long> versions = new(StringComparer.Ordinal);

    public string Read(string key)
    {
        lock (gate) return Vault.Get(key) ?? "";
    }

    public string Save(string key, string value)
    {
        lock (gate)
        {
            if (trim) value = value.Trim();
            Vault.Set(key, value);
            versions[key] = versions.GetValueOrDefault(key) + 1;
            return value;
        }
    }

    public ICredentialEdit? Open(string key, Func<bool> selected)
    {
        lock (gate)
        {
            if (!selected()) return null;
            return new Edit(this, key, selected, versions.GetValueOrDefault(key), Read(key));
        }
    }

    private sealed class Edit(CredentialVault owner, string key, Func<bool> selected, long version,
        string initial) : ICredentialEdit
    {
        private string? expected = initial;
        public bool HasValue => expected is { Length: > 0 };

        private bool Current()
        {
            // Account changes and in-process replacements invalidate the handle
            // even if the same value is later restored. Also check OS-side edits.
            if (expected != null && version == owner.versions.GetValueOrDefault(key)
                && selected() && expected == owner.Read(key)) return true;
            expected = null;
            return false;
        }

        public string? Reveal()
        {
            lock (owner.gate) return Current() ? expected : null;
        }

        public bool TrySave(string value)
        {
            lock (owner.gate)
            {
                if (!Current()) return false;
                expected = owner.Save(key, value);
                version = owner.versions[key];
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner.gate) expected = null;
        }
    }
}
