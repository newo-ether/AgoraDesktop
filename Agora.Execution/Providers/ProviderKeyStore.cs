using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Reserve only the provider names being edited. A keyring callback may
// re-enter from any thread. Expose the published keys until settings commit.
internal sealed class ProviderKeyStore(IProviderKeyVault vault, object publicationGate)
{
    internal IProviderKeyVault Vault => vault;
    private readonly HashSet<string> editing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> prior = new(StringComparer.OrdinalIgnoreCase);

    // A model choice can span an asynchronous credential lookup and a
    // mailbox wait. Check this identity under publicationGate at admission.
    internal object Publication { get; private set; } = new();
    internal void RetireReads() => Publication = new();
    private TaskCompletionSource? closing;

    internal Task CloseAsync()
    {
        lock (publicationGate)
        {
            closing ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (editing.Count == 0) closing.TrySetResult();
            return closing.Task;
        }
    }

    private string? Get(string target)
    {
        lock (publicationGate)
            if (prior.TryGetValue(target, out var old)) return old;
        return vault.Get(target);
    }

    // The OS can prompt to unlock a keyring. Read on the caller without
    // excluding automation and publish only if the entire selection survived.
    // A replacement key may retain exactly the same settings and key ID.
    internal T ReadPublished<T>(DesktopSettingsStore settings, Func<JsonObject, T> read,
        Func<JsonObjectPayload, T, bool>? publish = null, Action? revoke = null)
    {
        while (true)
        {
            object observed;
            lock (publicationGate) observed = Publication;
            try
            {
                var document = settings.Read();
                var value = read(JsonNode.Parse(document.Json)!.AsObject());
                // Observe external replacement before publication, without
                // blocking the scheduler on the settings writer or filesystem.
                if (!ReferenceEquals(document, settings.Read())) continue;
                lock (publicationGate)
                {
                    if (observed != Publication || !settings.IsCurrent(document)) continue;
                    if (publish == null || publish(document, value)) return value;
                }
            }
            catch
            {
                lock (publicationGate)
                    if (observed == Publication) revoke?.Invoke();
                throw;
            }
        }
    }

    private static string? Text(JsonObject root, string key) =>
        root[key] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;

    internal const string LegacyKeyId = "legacy";
    private static string CompositeKeyTarget(string provider, string id) => provider + "\u001f" + id;

    private static JsonObject? KeyCatalog(JsonObject root, string name) =>
        (root["providerKeys"] as JsonObject)?[name] as JsonObject;

    internal string? Active(JsonObject root, string name)
    {
        var catalog = KeyCatalog(root, name);
        if (catalog is null) return Get(name);
        // A missing legacy mirror must not disable an intact multi-key entry.
        var id = Text(catalog, "active");
        return string.IsNullOrWhiteSpace(id) ? null : Get(CompositeKeyTarget(name, id));
    }

    internal (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) Read(JsonObject root, string name)
    {
        var catalog = KeyCatalog(root, name);
        if (catalog?["keys"] is JsonArray keys)
        {
            var entries = new List<DesktopProviderKeyEntry>();
            foreach (var item in keys.OfType<JsonObject>())
            {
                var id = Text(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                entries.Add(new(id, Text(item, "name") ?? "", Get(CompositeKeyTarget(name, id)) ?? ""));
            }
            return (entries, Text(catalog, "active"));
        }
        var legacy = Get(name);
        return legacy is { Length: > 0 } ? ([new(LegacyKeyId, "Default", legacy)], LegacyKeyId) : ([], null);
    }

    private static JsonObject? StageKeys(JsonObject root, string? previous, string? name,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, Dictionary<string, string?> changes)
    {
        var catalog = previous == null ? null : KeyCatalog(root, previous)?.DeepClone().AsObject();
        if (previous is not null)
        {
            if (catalog?["keys"] is JsonArray old)
                foreach (var item in old.OfType<JsonObject>())
                    if (Text(item, "id") is { Length: > 0 } id) changes[CompositeKeyTarget(previous, id)] = null;
            changes[previous] = null;
        }
        if (name is null || keys.Count == 0) return null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var array = new JsonArray();
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key.Id) || key.Id.Any(char.IsControl) || !ids.Add(key.Id)
                || string.IsNullOrWhiteSpace(key.Secret))
                throw new ArgumentException("Each API key needs a unique ID and a nonempty secret.");
            changes[CompositeKeyTarget(name, key.Id)] = key.Secret;
            var original = (catalog?["keys"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => Text(item, "id") == key.Id);
            var metadata = original?.DeepClone().AsObject() ?? new JsonObject();
            metadata["id"] = key.Id;
            metadata["name"] = key.Name;
            array.Add(metadata);
        }
        var active = keys.FirstOrDefault(k => k.Id == activeId) ?? keys[0];
        changes[name] = active.Secret;
        catalog ??= new JsonObject();
        catalog["active"] = active.Id;
        catalog["keys"] = array;
        return catalog;
    }

    internal void Commit(DesktopSettingsStore settings, JsonObject before, string? previous, string? name,
        IReadOnlyList<DesktopProviderKeyEntry> keys, string? activeId, Action<JsonObject> publish, Action published, Action? validate = null)
    {
        var names = new[] { previous, name }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var catalog = StageKeys(before, previous, name, keys, activeId, changes);
        var original = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var undo = new Stack<string>();
        bool committed = false;
        lock (publicationGate)
        {
            ObjectDisposedException.ThrowIf(closing != null, this);
            SettingsDeletion.Require(!names.Any(editing.Contains) && !changes.Keys.Any(prior.ContainsKey));
            editing.UnionWith(names);
        }
        try
        {
            foreach (var target in changes.Keys) original.Add(target, vault.Get(target));
            if (name != null && !string.Equals(previous, name, StringComparison.OrdinalIgnoreCase) &&
                (original.TryGetValue(name, out var existing) ? existing : vault.Get(name)) != null)
                throw new InvalidOperationException("This name already has saved credentials. Choose a different provider name.");

            // Readers that started before staging must retry. From here through
            // rollback even a partially written multi-key edit presents old values.
            lock (publicationGate)
            {
                foreach (var pair in original) prior.Add(pair.Key, pair.Value);
                RetireReads();
                validate?.Invoke();
            }
            foreach (var (target, value) in changes.OrderBy(pair => pair.Value is null))
            {
                if (original[target] == value) continue;
                SettingsDeletion.Require(vault.Get(target) == original[target]);
                undo.Push(target);
                Write(target, value);
            }
            foreach (var (target, value) in changes) SettingsDeletion.Require(vault.Get(target) == value);

            lock (publicationGate)
            {
                // Reapply model/reference changes to the latest settings document.
                settings.Update(root =>
                {
                    foreach (var owner in names)
                        SettingsDeletion.Require(JsonNode.DeepEquals(KeyCatalog(before, owner), KeyCatalog(root, owner)));
                    publish(root);
                    if (previous != null) (root["providerKeys"] as JsonObject)?.Remove(previous);
                    if (catalog == null) return;
                    if (root["providerKeys"] is not JsonObject store) root["providerKeys"] = store = new JsonObject();
                    store[name!] = catalog;
                });
                committed = true;
                foreach (var pair in changes) prior[pair.Key] = pair.Value;
                RetireReads();
                published();
            }
        }
        catch (Exception failure) when (!committed)
        {
            List<Exception> errors = [failure];
            while (undo.TryPop(out var target))
            {
                try
                {
                    // A vault write can throw after taking effect. Never undo a
                    // newer value installed by an independent writer.
                    if (vault.Get(target) == changes[target]) Write(target, original[target]);
                }
                catch (Exception rollback) { errors.Add(rollback); }
            }
            if (errors.Count > 1)
                throw new InvalidOperationException("Credential rollback failed. Check the provider keys before retrying.",
                    new AggregateException(errors));
            throw;
        }
        finally
        {
            lock (publicationGate)
            {
                foreach (var target in changes.Keys) prior.Remove(target);
                editing.ExceptWith(names);
                RetireReads();
                if (editing.Count == 0) closing?.TrySetResult();
            }
        }
    }

    private void Write(string target, string? value)
    {
        if (value == null) vault.Delete(target);
        else vault.Set(target, value);
    }
}
