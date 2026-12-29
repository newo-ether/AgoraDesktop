using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed record ProviderKeySummary(string Id, string Name, string Preview)
{
    public static string Mask(string key) => key.Length switch
    {
        0 => "",
        <= 8 => "••••••••",
        _ => key[..4] + "••••••••" + key[^4..]
    };
}

public interface IProviderConnectionEdit : IDisposable
{
    IReadOnlyList<ProviderKeySummary> Keys { get; }
    string? ActiveKeyId { get; }
    bool KeysChanged { get; }
    string? ReadForEdit(string id);
    void ChangeKey(string? id, string name, string value);
    void Select(string id);
    void Remove(string id);
    bool TrySave(string name, ProviderProtocol protocol, string address);
}

public sealed partial class DesktopRuntime
{
    IProviderConnectionEdit? IProviderCatalogEditor.BeginConnectionEdit(DesktopProviderInfo? source, DesktopProviderOption? builtIn)
    {
        lock (automationGate)
        {
            var root = ProviderRoot();
            if (source != null)
            {
                if (builtIn != null || source.IsAccountProvider || !ConnectionEdit.Matches(root, source)) return null;
            }
            else if (builtIn != null && (DesktopProviderCatalog.IsAccountProvider(builtIn.Name) ||
                !ReadBuiltInProviderOptions().Contains(builtIn) || Providers(root).Any(p => p.Name == builtIn.Name))) return null;
            return new ConnectionEdit(this, root, source, builtIn);
        }
    }

    private sealed class ConnectionEdit : IProviderConnectionEdit
    {
        private readonly DesktopRuntime runtime;
        private readonly DesktopProviderInfo? source;
        private readonly DesktopProviderOption? builtIn;
        private readonly long revision;
        private IReadOnlyList<DesktopProviderKeyEntry> original = [];
        private readonly string? originalActive;
        private readonly List<DesktopProviderKeyEntry> keys;
        private bool closed;

        public ConnectionEdit(DesktopRuntime runtime, JsonObject root, DesktopProviderInfo? source, DesktopProviderOption? builtIn)
        {
            this.runtime = runtime;
            this.source = source;
            this.builtIn = builtIn;
            if (source != null)
            {
                revision = runtime.providerRevisions.GetValueOrDefault(source.Name).Connection;
                (original, originalActive) = ReadKeys(runtime, root, source.Name);
            }
            keys = [.. original];
            ActiveKeyId = originalActive ?? (keys.Count == 1 ? keys[0].Id : null);
        }

        internal static bool Matches(JsonObject root, DesktopProviderInfo source) =>
            Providers(root).FirstOrDefault(p => p.Name == source.Name) is { } current &&
            current with { Models = source.Models } == source;

        internal static (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadKeys(
            DesktopRuntime runtime, JsonObject root, string name)
        {
            var catalog = KeyCatalog(root, name);
            if (catalog?["keys"] is JsonArray keys)
            {
                var entries = new List<DesktopProviderKeyEntry>();
                foreach (var item in keys.OfType<JsonObject>())
                {
                    var id = Text(item, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    entries.Add(new(id, Text(item, "name") ?? "", runtime.vault.Get(CompositeKeyTarget(name, id)) ?? ""));
                }
                return (entries, Text(catalog, "active"));
            }
            var legacy = runtime.vault.Get(name);
            return legacy is { Length: > 0 } ? ([new(LegacyKeyId, "Default", legacy)], LegacyKeyId) : ([], null);
        }

        private bool Current(JsonObject root)
        {
            if (closed) return false;
            if (source == null) return true;
            if (runtime.providerRevisions.GetValueOrDefault(source.Name).Connection != revision || !Matches(root, source))
                return false;
            var (entries, active) = ReadKeys(runtime, root, source.Name);
            return active == originalActive && entries.SequenceEqual(original);
        }

        public IReadOnlyList<ProviderKeySummary> Keys
        {
            get
            {
                lock (runtime.automationGate)
                    return [.. keys.Select(entry => new ProviderKeySummary(entry.Id, entry.Name, ProviderKeySummary.Mask(entry.Secret)))];
            }
        }
        public string? ActiveKeyId { get; private set; }
        public bool KeysChanged
        {
            get
            {
                lock (runtime.automationGate)
                    return !keys.SequenceEqual(original) || ActiveKeyId != (originalActive ?? (original.Count == 1 ? original[0].Id : null));
            }
        }

        public string? ReadForEdit(string id)
        {
            lock (runtime.automationGate)
                return !closed && Current(runtime.ProviderRoot()) ? keys.FirstOrDefault(entry => entry.Id == id)?.Secret : null;
        }

        public void ChangeKey(string? id, string name, string value)
        {
            lock (runtime.automationGate)
            {
                if (closed) return;
                if (id == null)
                {
                    id = Guid.NewGuid().ToString("N");
                    keys.Add(new(id, name, value));
                    ActiveKeyId ??= id;
                }
                else
                {
                    int index = keys.FindIndex(entry => entry.Id == id);
                    if (index >= 0) keys[index] = new(id, name, value);
                }
            }
        }

        public void Select(string id)
        {
            lock (runtime.automationGate)
                if (!closed && keys.Any(entry => entry.Id == id)) ActiveKeyId = id;
        }

        public void Remove(string id)
        {
            lock (runtime.automationGate)
            {
                if (closed) return;
                keys.RemoveAll(entry => entry.Id == id);
                if (ActiveKeyId == id) ActiveKeyId = keys.FirstOrDefault()?.Id;
            }
        }

        public bool TrySave(string name, ProviderProtocol protocol, string address)
        {
            lock (runtime.automationGate)
            {
                bool fixedName = source?.BuiltIn == true || builtIn != null;
                if (closed || fixedName && name != (source?.Name ?? builtIn?.Name)) return false;
                try { Save(runtime, source?.Name, new(name, protocol, address, fixedName, []), keys, ActiveKeyId, this); }
                catch (SettingsDeletion.Changed) { return false; }
                Dispose();
                return true;
            }
        }

        internal static void Save(DesktopRuntime runtime, string? previous, DesktopProviderInfo provider,
            IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, ConnectionEdit? editor = null)
        {
            lock (runtime.automationGate)
            {
                runtime.CommitWithVault((root, changes) =>
                {
                    if (editor != null) SettingsDeletion.Require(editor.Current(root));
                    var providers = Providers(root);
                    int index = providers.FindIndex(p => p.Name == previous);
                    if (previous is not null && index < 0) throw new InvalidOperationException("This provider no longer exists.");
                    ValidateProvider(providers, provider, index);
                    if (!string.Equals(previous, provider.Name, StringComparison.OrdinalIgnoreCase)
                        && runtime.vault.Get(provider.Name) is not null)
                        throw new InvalidOperationException("This name already has saved credentials. Choose a different provider name.");
                    if (index < 0) providers.Add(provider);
                    else providers[index] = provider with
                    {
                        Models = providers[index].Models,
                        PromptCacheEnabled = providers[index].PromptCacheEnabled
                    };
                    WriteProviders(root, providers, previous, provider.Name);
                    if (previous is not null && previous != provider.Name) MoveReferences(root, previous, provider.Name);
                    StageKeys(root, previous, provider.Name, keys, activeId, changes);
                });
                runtime.ProviderEdited(previous, provider.Name);
            }
        }

        public void Dispose()
        {
            lock (runtime.automationGate)
            {
                closed = true;
                keys.Clear();
                original = [];
                ActiveKeyId = null;
            }
        }
    }
}
