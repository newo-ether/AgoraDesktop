using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public const string DefaultTitlePrompt =
        "You are a title generator. Output only a short title in the same language as the conversation.";
    public bool AutoGenerateTitle => ReadSwitch("titleGenerationEnabled", true);
    public bool TitleNotifications => ReadSwitch("titleGenerationNotificationsEnabled", false);

    public string? TitleModel => TitleSetting(Settings.Read().Element, "titleGenerationModel");
    public string TitlePrompt => TitleSetting(Settings.Read().Element, "titleGenerationPrompt") ?? DefaultTitlePrompt;

    private static string? TitleSetting(JsonElement settings, string key) =>
        settings.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(entry.GetString()) ? entry.GetString() : null;

    public Task<bool> ToggleChatPinAsync(string id, bool expected) =>
        Host.OpenConversation(id).InvokeAsync(() => Store.TryTogglePin(id, expected, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private ChatTitleService? titles;
    private ChatTitleService Titles => LazyInitializer.EnsureInitialized(ref titles,
        () => new ChatTitleService(Host, Store, () => AutoGenerateTitle, SelectTitleModel, MeteredClient));

    private (OpenAiChatConfiguration Config, string System) SelectTitleModel(string? fallback)
    {
        var settings = Settings.Read().Element;
        var config = ReadChatModels(TitleSetting(settings, "titleGenerationModel") ?? fallback).Configuration
            ?? throw new InvalidOperationException("Select an available title model.");
        var system = TitleSetting(settings, "titleGenerationPrompt") ?? DefaultTitlePrompt;
        return (config, system);
    }

    internal static string InitialTitle(string text) => ChatTitleService.InitialTitle(text);

    public Task<bool> RenameChatAsync(StoredConversation conversation, string title, CancellationToken token = default,
        bool manual = true) => Titles.RenameChatAsync(conversation, title, token, manual);

    public Task<bool> GenerateChatTitleAsync(string id, CancellationToken token, bool automatic = false) =>
        Titles.GenerateChatTitleAsync(id, token, automatic);
}
