using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// A missing edit preserves the latest stored value. An explicit empty edit restores automatic lookup.
public sealed record ModelContextEdit(int? Tokens);

public static class ModelContextDefaults
{
    private static readonly ConcurrentDictionary<string, Dictionary<string, int>> Groups = new();

    public static bool Valid(int tokens) => tokens is >= 128 and <= 100_000_000;

    public static int? Parse(string input)
    {
        string text = input.Trim();
        if (text.Length is 0 or > 15) return null;
        int unit = text[^1] switch { 'K' or 'k' => 1024, 'M' or 'm' => 1048576, _ => 1 };
        if (unit > 1) text = text[..^1];
        int value = 0;
        foreach (var c in text)
        {
            int digit = CharUnicodeInfo.GetDecimalDigitValue(c);
            if (digit < 0) return null;
            value = value * 10 + digit;
            if ((long)value * unit > 100_000_000) return null;
        }
        return Valid(value * unit) ? value * unit : null;
    }

    // Android model_context.py generates this exact, provider-aware index.
    public static int? Automatic(DesktopModelReference model)
    {
        string provider = model.Provider switch
        {
            "Open Router" => "openrouter", "OpenCode Go" => "opencode-go",
            "OpenCode Account" => "opencode", "Qwen" => "alibaba", "DeepSeek Account" => "deepseek",
            _ => model.Provider.ToLowerInvariant()
        };
        var raw = model.Model;
        string name = (raw.StartsWith("models/", StringComparison.Ordinal) ? raw[7..] : raw).Trim().ToLowerInvariant();
        if (name.Length == 0 || name.Contains('|') || provider.Contains('|')) return null;
        int? Lookup(string id)
        {
            if (id.Length == 0) return null;
            if (Group("providers").TryGetValue(provider + "|" + id, out int routed)) return routed;
            return Group(Bucket(id)).TryGetValue(id, out int size) ? size : null;
        }
        int? Variant(string id) => Lookup(id) ?? (id.EndsWith(":batch", StringComparison.Ordinal) ||
            id.EndsWith(":free", StringComparison.Ordinal) ? Lookup(id[..id.LastIndexOf(':')]) : null);
        int slash = name.LastIndexOf('/');
        return Variant(name) ?? (slash < 0 ? null : Variant(name[(slash + 1)..]));
    }

    private static string Bucket(string id)
    {
        if (id.StartsWith("glm-", StringComparison.Ordinal)) return "glm";
        if (id.StartsWith("gpt-", StringComparison.Ordinal)) return "gpt";
        if (id.StartsWith("gemini-", StringComparison.Ordinal)) return "gemini";
        if (id.StartsWith("deepseek-", StringComparison.Ordinal)) return "deepseek";
        int slash = id.IndexOf('/');
        if (slash > 0 && id[..slash] is "anthropic" or "azure" or "bedrock_converse" or "bedrock_mantle" or "google")
            return id[..slash];
        return id[0] is >= 'a' and <= 'z' ? id[..1] : "other";
    }

    private static Dictionary<string, int> Group(string group) => Groups.GetOrAdd(group, key =>
    {
        using var stream = typeof(ModelContextDefaults).Assembly.GetManifestResourceStream($"Context/{key}.tsv");
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        if (stream == null) return values;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } row)
        {
            int tab = row.IndexOf('\t');
            if (tab > 0 && int.TryParse(row.AsSpan(tab + 1), CultureInfo.InvariantCulture, out int size) && Valid(size))
                values.Add(row[..tab], size);
        }
        return values;
    });

    internal static int Resolve(JsonElement settings, DesktopModelReference? model, int global) =>
        model == null ? global : Saved(settings, model) ?? Automatic(model) ?? global;

    internal static int? Saved(JsonElement settings, DesktopModelReference model) =>
        settings.TryGetProperty("modelContextWindows", out var map) && map.ValueKind == JsonValueKind.Object &&
        map.TryGetProperty(model.Prefixed, out var entry) && entry.ValueKind == JsonValueKind.Number &&
        entry.TryGetInt32(out int size) && Valid(size) ? size : null;

    internal static void Edit(JsonObject root, DesktopModelReference? original, DesktopModelReference? model, ModelContextEdit? edit)
    {
        if (original == model && edit == null) return;
        if (edit?.Tokens is int size && !Valid(size)) throw new ArgumentOutOfRangeException(nameof(edit));
        var map = root["modelContextWindows"] as JsonObject ?? new JsonObject();
        JsonNode? previous = null;
        if (original != null) map.Remove(original.Prefixed, out previous);
        if (model != null)
        {
            if (edit?.Tokens is int tokens) map[model.Prefixed] = tokens;
            else if (edit != null) map.Remove(model.Prefixed);
            else if (previous != null) map[model.Prefixed] = previous;
        }
        // An empty map also clears a previously imported portable value.
        root["modelContextWindows"] = map;
    }
}
