using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ChatTitlePreferences(DesktopSettingsStore store, ModelCatalogOperations models,
    Func<string, bool, bool> readSwitch)
{
    public const string DefaultTitlePrompt =
        "You are a title generator. Output only a short title in the same language as the conversation.";
    public bool AutoGenerateTitle => readSwitch("titleGenerationEnabled", true);
    public bool TitleNotifications => readSwitch("titleGenerationNotificationsEnabled", false);

    public string? TitleModel => TitleSetting(store.Read().Element, "titleGenerationModel");
    public string TitlePrompt => TitleSetting(store.Read().Element, "titleGenerationPrompt") ?? DefaultTitlePrompt;

    private static string? TitleSetting(JsonElement settings, string key) =>
        settings.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(entry.GetString()) ? entry.GetString() : null;

    internal (OpenAiChatConfiguration Config, string System) SelectTitleModel(string? fallback)
    {
        var settings = store.Read().Element;
        var config = models.ReadChatModels(TitleSetting(settings, "titleGenerationModel") ?? fallback).Configuration
            ?? throw new InvalidOperationException("Select an available title model.");
        var system = TitleSetting(settings, "titleGenerationPrompt") ?? DefaultTitlePrompt;
        return (config, system);
    }
}
