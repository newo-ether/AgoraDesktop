using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopProviderKeyEntry(string Id, string Name, string Secret)
{
    public override string ToString() => Name;
}

public sealed partial class DesktopRuntime
{
    private readonly ProviderKeyStore providerKeys;
    private IProviderKeyVault vault => providerKeys.Vault;

    // Read-only. A legacy entry is migrated only when the user commits an edit.
    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name)
    {
        lock (automationGate) return providerKeys.Read(ProviderRoot(), name);
    }

    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;

    public string? GetProviderKey(string name)
    {
        lock (automationGate) return ActiveKey(ProviderRoot(), name);
    }

    private string? ActiveKey(JsonObject root, string name) => providerKeys.Active(root, name);

    public void SetProviderKey(string name, string? key) =>
        CommitProviderKeys(name, string.IsNullOrEmpty(key) ? [] : [new(ProviderKeyStore.LegacyKeyId, "Default", key)], ProviderKeyStore.LegacyKeyId);

    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        lock (automationGate)
        {
            var provider = GetProvider(name) ?? throw new InvalidOperationException("This provider no longer exists.");
            SaveProviderDraft(name, provider, keys, activeId);
        }
    }
}
