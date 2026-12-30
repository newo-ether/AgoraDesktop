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
        return providerKeys.ReadPublished(Settings, root =>
        {
            if (source != null)
            {
                if (builtIn != null || source.IsAccountProvider || !ConnectionEdit.Matches(root, source)) return null;
            }
            else if (builtIn != null && (DesktopProviderCatalog.IsAccountProvider(builtIn.Name) ||
                !ReadBuiltInProviderOptions().Contains(builtIn) || Providers(root).Any(p => p.Name == builtIn.Name))) return null;
            return new ConnectionEdit(this, root, source, builtIn);
        });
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
        private bool closed, saving;

        public ConnectionEdit(DesktopRuntime runtime, JsonObject root, DesktopProviderInfo? source, DesktopProviderOption? builtIn)
        {
            this.runtime = runtime;
            this.source = source;
            this.builtIn = builtIn;
            if (source != null)
            {
                lock (runtime.automationGate)
                    revision = runtime.providerRevisions.GetValueOrDefault(source.Name).Connection;
                (original, originalActive) = runtime.providerKeys.Read(root, source.Name);
            }
            keys = [.. original];
            ActiveKeyId = originalActive ?? (keys.Count == 1 ? keys[0].Id : null);
        }

        internal static bool Matches(JsonObject root, DesktopProviderInfo source) =>
            Providers(root).FirstOrDefault(p => p.Name == source.Name) is { } current &&
            current with { Models = source.Models } == source;

        private bool Current(JsonObject root) => !closed && (source == null ||
            runtime.providerRevisions.GetValueOrDefault(source.Name).Connection == revision && Matches(root, source));

        private bool SameKeys((IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) state) =>
            state.ActiveId == originalActive && state.Keys.SequenceEqual(original);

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
                if (closed) return null;
            var state = source == null ? default : runtime.ReadProviderKeyState(source.Name);
            lock (runtime.automationGate)
                return Current(runtime.ProviderRoot()) && (source == null || SameKeys(state))
                    ? keys.FirstOrDefault(entry => entry.Id == id)?.Secret : null;
        }

        public void ChangeKey(string? id, string name, string value)
        {
            lock (runtime.automationGate)
            {
                if (closed || saving) return;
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
                if (!closed && !saving && keys.Any(entry => entry.Id == id)) ActiveKeyId = id;
        }

        public void Remove(string id)
        {
            lock (runtime.automationGate)
            {
                if (closed || saving) return;
                keys.RemoveAll(entry => entry.Id == id);
                if (ActiveKeyId == id) ActiveKeyId = keys.FirstOrDefault()?.Id;
            }
        }

        public bool TrySave(string name, ProviderProtocol protocol, string address)
        {
            bool fixedName = source?.BuiltIn == true || builtIn != null;
            DesktopProviderKeyEntry[] selected;
            string? active;
            lock (runtime.automationGate)
            {
                if (closed || saving || fixedName && name != (source?.Name ?? builtIn?.Name)) return false;
                selected = keys.ToArray();
                active = ActiveKeyId;
                saving = true;
            }
            try
            {
                Save(runtime, source?.Name, new(name, protocol, address, fixedName, []), selected, active, this);
                Dispose();
                return true;
            }
            catch (SettingsDeletion.Changed) { return false; }
            finally { lock (runtime.automationGate) saving = false; }
        }

        internal static void Save(DesktopRuntime runtime, string? previous, DesktopProviderInfo provider,
            IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, ConnectionEdit? editor = null,
            long? expectedRevision = null)
        {
            JsonObject before;
            DesktopProviderInfo? source;
            long revision;
            lock (runtime.automationGate)
            {
                before = runtime.ProviderRoot();
                var initial = Providers(before);
                source = initial.FirstOrDefault(item => item.Name == previous);
                revision = previous == null ? 0 : runtime.providerRevisions.GetValueOrDefault(previous).Connection;
                SettingsDeletion.Require(expectedRevision == null || expectedRevision == revision);
                if (editor != null) SettingsDeletion.Require(editor.Current(before));
                if (previous != null && source == null) throw new InvalidOperationException("This provider no longer exists.");
                ProviderCatalogJson.Validate(initial, provider, initial.FindIndex(item => item.Name == previous));
            }
            runtime.providerKeys.Commit(runtime.Settings, before, previous, provider.Name, keys, activeId, root =>
            {
                SettingsDeletion.Require(editor?.closed != true && (source == null ||
                    runtime.providerRevisions.GetValueOrDefault(source.Name).Connection == revision && Matches(root, source)));
                var providers = Providers(root);
                int index = providers.FindIndex(p => p.Name == previous);
                ProviderCatalogJson.Validate(providers, provider, index);
                if (index < 0) providers.Add(provider);
                else providers[index] = provider with
                {
                    Models = providers[index].Models,
                    PromptCacheEnabled = providers[index].PromptCacheEnabled
                };
                ProviderCatalogJson.Write(root, providers, previous, provider.Name);
                if (previous is not null && previous != provider.Name) MoveReferences(root, previous, provider.Name);
            }, (root, key) => runtime.PrepareProviderEdit(root, previous, provider.Name, key), () =>
            {
                // The reservation has captured all original keys for this address.
                if (editor != null)
                    SettingsDeletion.Require(editor.Current(before) && (previous == null ||
                        editor.SameKeys(runtime.providerKeys.Read(before, previous))));
            });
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
