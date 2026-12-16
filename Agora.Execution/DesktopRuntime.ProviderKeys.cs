using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopProviderKeyEntry(string Id, string Name, string Secret)
{
    public override string ToString() => Name;
}

public sealed partial class DesktopRuntime
{
    private readonly IProviderKeyVault vault;
    private const string LegacyKeyId = "legacy";
    private static string CompositeKeyTarget(string provider, string id) => provider + "\u001f" + id;

    private static JsonObject? KeyCatalog(JsonObject root, string name) =>
        (root["providerKeys"] as JsonObject)?[name] as JsonObject;

    // Read-only. A legacy entry is migrated only when the user commits an edit.
    public (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name)
    {
        lock (automationGate)
        {
            var catalog = KeyCatalog(ProviderRoot(), name);
            if (catalog?["keys"] is JsonArray keys)
            {
                var entries = new List<DesktopProviderKeyEntry>();
                foreach (var item in keys.OfType<JsonObject>())
                {
                    var id = Text(item, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    entries.Add(new(id, Text(item, "name") ?? "", vault.Get(CompositeKeyTarget(name, id)) ?? ""));
                }
                return (entries, Text(catalog, "active"));
            }
            var legacy = vault.Get(name);
            return legacy is { Length: > 0 } ? ([new(LegacyKeyId, "Default", legacy)], LegacyKeyId) : ([], null);
        }
    }

    public IReadOnlyList<DesktopProviderKeyEntry> ReadProviderKeys(string name) => ReadProviderKeyState(name).Keys;

    public string? GetProviderKey(string name)
    {
        lock (automationGate) return ActiveKey(ProviderRoot(), name);
    }

    private string? ActiveKey(JsonObject root, string name)
    {
        var catalog = KeyCatalog(root, name);
        if (catalog is null) return vault.Get(name);
        // A missing legacy mirror must not disable an intact multi-key entry.
        var id = Text(catalog, "active");
        return string.IsNullOrWhiteSpace(id) ? null : vault.Get(CompositeKeyTarget(name, id));
    }

    public void SetProviderKey(string name, string? key) =>
        CommitProviderKeys(name, string.IsNullOrEmpty(key) ? [] : [new(LegacyKeyId, "Default", key)], LegacyKeyId);

    public void CommitProviderKeys(string name, IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId)
    {
        lock (automationGate)
        {
            var provider = GetProvider(name) ?? throw new InvalidOperationException("This provider no longer exists.");
            SaveProviderDraft(name, provider, keys, activeId);
        }
    }

    private static void StageKeys(JsonObject root, string? previous, string? name,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, Dictionary<string, string?> changes)
    {
        if (previous is not null)
        {
            if (KeyCatalog(root, previous)?["keys"] is JsonArray old)
                foreach (var item in old.OfType<JsonObject>())
                    if (Text(item, "id") is { Length: > 0 } id) changes[CompositeKeyTarget(previous, id)] = null;
            changes[previous] = null;
            (root["providerKeys"] as JsonObject)?.Remove(previous);
        }
        if (name is null || keys.Count == 0) return;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var array = new JsonArray();
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key.Id) || key.Id.Any(char.IsControl) || !ids.Add(key.Id)
                || string.IsNullOrWhiteSpace(key.Secret))
                throw new ArgumentException("Each API key needs a unique ID and a nonempty secret.");
            changes[CompositeKeyTarget(name, key.Id)] = key.Secret;
            array.Add(new JsonObject { ["id"] = key.Id, ["name"] = key.Name });
        }
        var active = keys.FirstOrDefault(k => k.Id == activeId) ?? keys[0];
        changes[name] = active.Secret;
        if (root["providerKeys"] is not JsonObject store) root["providerKeys"] = store = new JsonObject();
        store[name] = new JsonObject { ["active"] = active.Id, ["keys"] = array };
    }

    // The settings owner atomically replaces its file. Journal the touched vault targets in
    // memory only, so a failed write, delete or settings publication can be compensated.
    private void CommitWithVault(Action<JsonObject, Dictionary<string, string?>> stage)
    {
        var undo = new Stack<(string Target, string? Secret)>();
        try
        {
            Settings.Update(root =>
            {
                var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                stage(root, changes);
                foreach (var (target, value) in changes.OrderBy(pair => pair.Value is null))
                {
                    var original = vault.Get(target);
                    if (original == value) continue;
                    undo.Push((target, original));
                    if (value is null) vault.Delete(target);
                    else vault.Set(target, value);
                }
            });
        }
        catch (Exception failure)
        {
            List<Exception> errors = [failure];
            while (undo.TryPop(out var entry))
            {
                try
                {
                    if (entry.Secret is null) vault.Delete(entry.Target);
                    else vault.Set(entry.Target, entry.Secret);
                }
                catch (Exception rollback) { errors.Add(rollback); }
            }
            if (errors.Count > 1)
                throw new InvalidOperationException("Credential rollback failed. Check the provider keys before retrying.",
                    new AggregateException(errors));
            throw;
        }
    }
}
