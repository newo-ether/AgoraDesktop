using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Agora.Execution;

namespace AgoraDesktop;

// UI copy only. Conversation data, saved names and wire identifiers are never translated.
internal static class UiText
{
    internal static readonly (string Code, string Label)[] Languages =
    [
        ("system", "System Default"), ("en", "English"), ("zh", "简体中文"), ("zh-Hant", "繁體中文"),
        ("es", "Español"), ("fr", "Français"), ("de", "Deutsch"), ("ru", "Русский"),
        ("pt-BR", "Português (Brasil)"), ("ja", "日本語"), ("ko", "한국어"), ("ar", "العربية"), ("vi", "Tiếng Việt"),
        ("pl", "Polski")
    ];

    private static readonly Dictionary<string, Dictionary<string, string>> Strings = Load();
    private static string language = "en";
    internal static string Language => language;
    // All resolved interface languages have a matching manual. English is served at the site root.
    internal static string DocumentationPrefix => language == "en" ? "" : language + "/";
    internal static string Selection { get; private set; } = "system";

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("AgoraDesktop.strings.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)!;
    }

    internal static void Initialize(Agora.Storage.SettingValue<string?> selection)
    {
        try { InitializeLanguage(selection.Read()); }
        catch (JsonException) { InitializeLanguage(); } // Non-string legacy values follow system language.
    }

    // Setup uses the system language and never opens the chat database.
    internal static void InitializeLanguage(string? code = null)
    {
        Selection = Array.Exists(Languages, option => option.Code == code) ? code! : "system";
        language = ToolStrings.Language(Selection);
    }

    internal static string ProviderLabel(string name, bool builtIn = true) =>
        builtIn ? DesktopModelNames.AccountLabel(name, language) : name;

    internal static string ProviderSummary(ProviderAvailability status) => status.State switch
    {
        ProviderState.SignedIn => status.Detail ?? Get("Signed in"),
        ProviderState.Address => status.Detail ?? string.Empty,
        ProviderState.NotSignedIn => Get("Not signed in"),
        ProviderState.NotConfigured => Get("Not configured"),
        ProviderState.ApiKey => Get("API key"),
        ProviderState.CredentialsUnavailable => Get("Credential store unavailable"),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    internal static string ContextLabel(ContextUsage usage) =>
        Get("~%1$s / %2$s tokens")
            .Replace("%1$s", ContextUsage.CompactLabel(usage.EstimatedTokens))
            .Replace("%2$s", ContextUsage.CompactLabel(usage.TokenBudget));

    // Storage's "Messages" denotes a count. The context legend names the content instead.
    internal static string ContextPartLabel(string key) => key switch
    {
        "system" => Get("System prompt"),
        "tools" => language == "de" ? "Tools" : Get("Tools"),
        "messages" => language switch
        {
            "zh" => "消息", "zh-Hant" => "訊息", "ja" => "メッセージ", "ko" => "메시지", _ => Get("Messages")
        },
        "free" => Get("Free"),
        "reserved" => Get("Reserved"),
        _ => key
    };

    // Replace indexed Android placeholders in a single pass. Arguments can contain literal
    // placeholders themselves (e.g. user titles) and translations may reorder them.
    internal static string Format(string template, params object?[] values) =>
        System.Text.RegularExpressions.Regex.Replace(Get(template), @"%([1-9])\$[ds]", match =>
            Convert.ToString(values[match.Groups[1].Value[0] - '1'], CultureInfo.CurrentCulture) ?? "");

    internal static string Detail(string label, object? value) => Format("%1$s: %2$s", label, value);

    public static string Get(string text) => language != "en" && Strings.TryGetValue(text, out var translations)
        && translations.TryGetValue(language, out var translated) ? translated : text;
}
