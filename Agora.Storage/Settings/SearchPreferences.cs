namespace Agora.Storage;

public sealed class WebSearchPreferences
{
    internal WebSearchPreferences(DesktopSettingsStore store)
    {
        Enabled = new(store, "webSearchEnabled", true);
        Provider = new(store, "webSearchProvider", null);
        UseDeepSeekKey = new(store, "webSearchUseDeepSeekProviderKey", false);
        BaseUrl = new(store, "webSearchBaseUrl", null);
        Limit = new(store, "webSearchNumResults", 5, n => Math.Clamp(n, 1, 10));
    }

    public SettingToggle Enabled { get; }
    public SettingValue<string?> Provider { get; }
    public SettingToggle UseDeepSeekKey { get; }
    public SettingValue<string?> BaseUrl { get; }
    public SettingValue<int> Limit { get; }
}

public sealed class ConversationSearchPreferences
{
    internal ConversationSearchPreferences(DesktopSettingsStore store)
    {
        Access = new(store, "accessPastConversations", true);
        Context = new(store, "searchContextWindow", 8, n => Math.Clamp(n, 4, 32));
        Limit = new(store, "searchMatchLimit", 10, n => Math.Clamp(n, 5, 30));
    }

    public SettingToggle Access { get; }
    public SettingValue<int> Context { get; }
    public SettingValue<int> Limit { get; }
}
