using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agora.Execution;

/// <summary>Android tool resources keyed by resource ID. Conversation values never undergo translation.</summary>
public static class ToolStrings
{
    private static readonly ConcurrentDictionary<string, Dictionary<string, string>> Resources = new();
    private static readonly Regex Format = new(@"%(?:(\d+)\$)?([sd%])", RegexOptions.CultureInvariant);

    public static string Language(string? language)
    {
        if (language is null or "system" or "") language = CultureInfo.CurrentUICulture.Name;
        if (language is "en" or "zh" or "zh-Hant" or "es" or "fr" or "de" or "ru" or "pt-BR" or "ja" or "ko" or "ar" or "vi" or "pl") return language;
        return language switch
        {
            "zh-TW" or "zh-HK" or "zh-MO" => "zh-Hant",
            _ when language.StartsWith("zh-Hant-", StringComparison.OrdinalIgnoreCase) => "zh-Hant",
            _ => language.Split('-')[0] switch
            {
                "pt" => "pt-BR",
                "zh" or "fr" or "de" or "es" or "ja" or "ko" or "ar" or "ru" or "vi" or "pl" => language.Split('-')[0],
                _ => "en"
            }
        };
    }

    private static Dictionary<string, string> Load(string locale)
    {
        using var file = typeof(ToolStrings).Assembly.GetManifestResourceStream($"ToolStrings/{locale}.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(file)!;
    }

    public static string Get(string language, string resourceId, params object?[] args)
    {
        language = Language(language);
        string? Lookup(string locale)
        {
            var data = Resources.GetOrAdd(locale, Load);
            if (!data.ContainsKey(resourceId + ".other")) return data.GetValueOrDefault(resourceId);
            int slot = resourceId == "tool_questions_mixed" ? 1 : 0;
            if (slot < args.Length && long.TryParse(args[slot]?.ToString(), out var n) &&
                data.TryGetValue(resourceId + "." + Quantity(locale, n), out string? form)) return form;
            return data.GetValueOrDefault(resourceId + ".other");
        }
        string template = Lookup(language) ?? Lookup("en") ?? resourceId;
        int next = 0;
        return Format.Replace(template, m =>
        {
            if (m.Groups[2].Value == "%") return "%";
            int index = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1 : next++;
            return index >= 0 && index < args.Length ? Convert.ToString(args[index], CultureInfo.InvariantCulture) ?? "" : m.Value;
        });
    }

    private static string Quantity(string locale, long n) => locale switch
    {
        "zh" or "zh-Hant" or "ja" or "ko" or "vi" => "other",
        "fr" or "pt-BR" when n is 0 or 1 => "one",
        "ar" when n == 0 => "zero",
        "ar" when n == 2 => "two",
        "ar" when n % 100 is >= 3 and <= 10 => "few",
        "ar" when n % 100 is >= 11 and <= 99 => "many",
        "ru" when n % 10 == 1 && n % 100 != 11 => "one",
        "pl" when n == 1 => "one",
        "ru" or "pl" when n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14) => "few",
        "ru" or "pl" => "many",
        _ => n == 1 ? "one" : "other"
    };
}
