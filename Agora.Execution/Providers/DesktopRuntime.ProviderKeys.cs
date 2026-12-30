using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopProviderKeyEntry(string Id, string Name, string Secret)
{
    public override string ToString() => Name;
}

public sealed partial class DesktopRuntime
{
    internal IRecordProtection LocalProtection => ExecutionPlatform.Current.Protection(vault is ISystemProviderKeyVault);

    private readonly ProviderKeyStore providerKeys;
    private IProviderKeyVault vault => providerKeys.Vault;

    // Read-only. A legacy entry is migrated only when the user commits an edit.
    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name)
    {
        return providerKeys.ReadPublished(Settings, root => providerKeys.Read(root, name));
    }

    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;

    public string? GetProviderKey(string name)
    {
        return providerKeys.ReadPublished(Settings, root => ActiveKey(root, name));
    }

    private string? ActiveKey(JsonObject root, string name) => providerKeys.Active(root, name);

    public void SetProviderKey(string name, string? key) =>
        CommitProviderKeys(name, string.IsNullOrEmpty(key) ? [] : [new(ProviderKeyStore.LegacyKeyId, "Default", key)], ProviderKeyStore.LegacyKeyId);

    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        DesktopProviderInfo provider;
        long revision;
        lock (automationGate)
        {
            provider = GetProvider(name) ?? throw new InvalidOperationException("This provider no longer exists.");
            revision = providerRevisions.GetValueOrDefault(name).Connection;
        }
        ConnectionEdit.Save(this, name, provider, keys, activeId, expectedRevision: revision);
    }
}
