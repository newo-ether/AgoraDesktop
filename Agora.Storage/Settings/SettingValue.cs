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

    private bool Read(JsonObject root) => root[key]?.GetValue<bool>() ?? fallback;
    public bool Enabled => store.Read().Element.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
        ? value.GetBoolean() : fallback;

    public void Toggle() => store.Update(root =>
    {
        var next = !Read(root);
        root[key] = next;
        if (linked != null) root[linked] = next;
    });
}
