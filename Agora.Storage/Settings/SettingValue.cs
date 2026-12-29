using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

// Only the storage assembly can bind a key. An editor receives a single
// value or a domain's fixed group of values, never the mutable JSON root.
public sealed class SettingValue<T>
{
    private readonly DesktopSettingsStore store;
    private readonly string key;
    private readonly T fallback;
    private readonly Func<T, T>? normalize;

    internal SettingValue(DesktopSettingsStore store, string key, T fallback, Func<T, T>? normalize = null)
    {
        this.store = store;
        this.key = key;
        this.fallback = fallback;
        this.normalize = normalize;
    }

    private T Read(JsonObject root)
    {
        var value = root[key] is { } node ? node.GetValue<T>() : fallback;
        return normalize == null ? value : normalize(value);
    }

    public T Read()
    {
        var value = store.Read().Element.TryGetProperty(key, out var node) && node.ValueKind != JsonValueKind.Null
            ? node.Deserialize<T>()! : fallback;
        return normalize == null ? value : normalize(value);
    }

    public bool TrySet(T expected, T next) => store.Edit(root =>
    {
        if (!EqualityComparer<T>.Default.Equals(Read(root), expected)) return false;
        var value = normalize == null ? next : normalize(next);
        if (value == null) root.Remove(key);
        else root[key] = JsonValue.Create(value);
        return true;
    }) != null;
}

public sealed class SettingToggle
{
    private readonly DesktopSettingsStore store;
    private readonly string key;
    private readonly bool fallback;
    private readonly string? linked;

    internal SettingToggle(DesktopSettingsStore store, string key, bool fallback, string? linked = null)
    {
        this.store = store;
        this.key = key;
        this.fallback = fallback;
        this.linked = linked;
    }

    public readonly record struct State(bool Enabled, bool? Linked);

    public State Read()
    {
        var root = store.Read().Element;
        bool ReadFlag(string name, bool missing) => root.TryGetProperty(name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : missing;
        bool enabled = ReadFlag(key, fallback);
        return new(enabled, linked == null ? null : ReadFlag(linked, enabled));
    }

    public bool Enabled => Read().Enabled;

    // The click applies to the state the user saw. An overlapping revocation
    // must never turn a request to switch off into a new permission grant.
    public bool TryChange(State displayed) => store.Edit(root =>
    {
        bool ReadFlag(string name, bool missing) => root[name] is JsonValue field && field.TryGetValue<bool>(out var flag)
            ? flag : missing;
        bool enabled = ReadFlag(key, fallback);
        if (displayed.Enabled != enabled || linked != null && displayed.Linked != ReadFlag(linked, enabled)) return false;
        root[key] = !displayed.Enabled;
        if (linked != null) root[linked] = !displayed.Enabled;
        return true;
    }) != null;
}
