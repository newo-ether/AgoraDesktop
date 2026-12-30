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

internal sealed class ConnectionEdit : IProviderConnectionEdit
{
    private readonly ProviderPublication state;
    private readonly DesktopProviderInfo? source;
    private readonly DesktopProviderOption? builtIn;
    private readonly long revision;
    private IReadOnlyList<DesktopProviderKeyEntry> original = [];
    private readonly string? originalActive;
    private readonly List<DesktopProviderKeyEntry> keys;
    private bool closed, saving;

    public ConnectionEdit(ProviderPublication state, JsonObject root, DesktopProviderInfo? source, DesktopProviderOption? builtIn)
    {
        this.state = state;
        this.source = source;
        this.builtIn = builtIn;
        if (source != null)
        {
            lock (state.Gate)
                revision = state.Revision(source.Name).Connection;
            (original, originalActive) = state.Keys.Read(root, source.Name);
        }
        keys = [.. original];
        ActiveKeyId = originalActive ?? (keys.Count == 1 ? keys[0].Id : null);
    }

    internal static bool Matches(JsonObject root, DesktopProviderInfo source) =>
        ProviderCatalogJson.Read(root).FirstOrDefault(p => p.Name == source.Name) is { } current &&
        current with { Models = source.Models } == source;

    private bool Current(JsonObject root) => !closed && (source == null ||
        state.Revision(source.Name).Connection == revision && Matches(root, source));

    private bool SameKeys((IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) state) =>
        state.ActiveId == originalActive && state.Keys.SequenceEqual(original);

    public IReadOnlyList<ProviderKeySummary> Keys
    {
        get
        {
            lock (state.Gate)
                return [.. keys.Select(entry => new ProviderKeySummary(entry.Id, entry.Name, ProviderKeySummary.Mask(entry.Secret)))];
        }
    }
    public string? ActiveKeyId { get; private set; }
    public bool KeysChanged
    {
        get
        {
            lock (state.Gate)
                return !keys.SequenceEqual(original) || ActiveKeyId != (originalActive ?? (original.Count == 1 ? original[0].Id : null));
        }
    }

    public string? ReadForEdit(string id)
    {
        lock (state.Gate)
            if (closed) return null;
        var snapshot = source == null ? default : state.ReadProviderKeyState(source.Name);
        lock (state.Gate)
            return Current(state.ReadRoot()) && (source == null || SameKeys(snapshot))
                ? keys.FirstOrDefault(entry => entry.Id == id)?.Secret : null;
    }

    public void ChangeKey(string? id, string name, string value)
    {
        lock (state.Gate)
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
        lock (state.Gate)
            if (!closed && !saving && keys.Any(entry => entry.Id == id)) ActiveKeyId = id;
    }

    public void Remove(string id)
    {
        lock (state.Gate)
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
        lock (state.Gate)
        {
            if (closed || saving || fixedName && name != (source?.Name ?? builtIn?.Name)) return false;
            selected = keys.ToArray();
            active = ActiveKeyId;
            saving = true;
        }
        try
        {
            Save(state, source?.Name, new(name, protocol, address, fixedName, []), selected, active, this);
            Dispose();
            return true;
        }
        catch (SettingsDeletion.Changed) { return false; }
        finally { lock (state.Gate) saving = false; }
    }

    internal static void Save(ProviderPublication state, string? previous, DesktopProviderInfo provider,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, ConnectionEdit? editor = null,
        long? expectedRevision = null)
    {
        JsonObject before;
        DesktopProviderInfo? source;
        long revision;
        lock (state.Gate)
        {
            before = state.ReadRoot();
            var initial = ProviderCatalogJson.Read(before);
            source = initial.FirstOrDefault(item => item.Name == previous);
            revision = previous == null ? 0 : state.Revision(previous).Connection;
            SettingsDeletion.Require(expectedRevision == null || expectedRevision == revision);
            if (editor != null) SettingsDeletion.Require(editor.Current(before));
            if (previous != null && source == null) throw new InvalidOperationException("This provider no longer exists.");
            ProviderCatalogJson.Validate(initial, provider, initial.FindIndex(item => item.Name == previous));
        }
        state.Keys.Commit(state.Settings, before, previous, provider.Name, keys, activeId, root =>
        {
            SettingsDeletion.Require(editor?.closed != true && (source == null ||
                state.Revision(source.Name).Connection == revision && Matches(root, source)));
            var providers = ProviderCatalogJson.Read(root);
            int index = providers.FindIndex(p => p.Name == previous);
            ProviderCatalogJson.Validate(providers, provider, index);
            if (index < 0) providers.Add(provider);
            else providers[index] = provider with
            {
                Models = providers[index].Models,
                PromptCacheEnabled = providers[index].PromptCacheEnabled
            };
            ProviderCatalogJson.Write(root, providers, previous, provider.Name);
            if (previous is not null && previous != provider.Name) ProviderConnections.MoveReferences(root, previous, provider.Name);
        }, (root, key) => state.PrepareProviderEdit(root, previous, provider.Name, key), () =>
        {
            // The reservation has captured all original keys for this address.
            if (editor != null)
                SettingsDeletion.Require(editor.Current(before) && (previous == null ||
                    editor.SameKeys(state.Keys.Read(before, previous))));
        });
    }

    public void Dispose()
    {
        lock (state.Gate)
        {
            closed = true;
            keys.Clear();
            original = [];
            ActiveKeyId = null;
        }
    }
}
