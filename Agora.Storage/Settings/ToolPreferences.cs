using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed class InstructionPermissions
{
    public SettingToggle Skills { get; }
    public SettingToggle SavedMemories { get; }
    public SettingToggle ActiveMemory { get; }

    internal InstructionPermissions(DesktopSettingsStore store)
    {
        // Keep imported read-only grants until access is explicitly changed.
        Skills = new(store, "accessSkills", false, "accessSkillsModify");
        SavedMemories = new(store, "accessSavedMemories", true);
        ActiveMemory = new(store, "accessActiveMemory", true);
    }
}

public sealed class TitlePreferences
{
    public SettingToggle Automatic { get; }
    public SettingToggle Notifications { get; }
    public SettingValue<string?> Model { get; }
    public SettingValue<string?> Prompt { get; }

    internal TitlePreferences(DesktopSettingsStore store)
    {
        static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
        Automatic = new(store, "titleGenerationEnabled", true);
        Notifications = new(store, "titleGenerationNotificationsEnabled", false);
        Model = new(store, "titleGenerationModel", null, Optional);
        Prompt = new(store, "titleGenerationPrompt", null, Optional);
    }
}

public sealed class AgentPreferences
{
    private readonly DesktopSettingsStore store;
    public SettingToggle Todo { get; }
    public SettingToggle Goal { get; }
    public SettingToggle PlanAfterCompact { get; }
    public SettingToggle Enabled { get; }
    public SettingToggle Deletion { get; }
    public SettingValue<string?> DisplayMode { get; }

    internal AgentPreferences(DesktopSettingsStore store)
    {
        this.store = store;
        Todo = new(store, "todoEnabled", true);
        Goal = new(store, "goalEnabled", true);
        PlanAfterCompact = new(store, "planAfterCompact", true);
        Enabled = new(store, "subagentToolsEnabled", false);
        Deletion = new(store, "subagentDeleteEnabled", false);
        DisplayMode = new(store, "subagentCapsuleDisplayMode", null);
    }

    private static HashSet<string> Models(JsonObject root) =>
        (root["subagentEnabledModels"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

    public bool TryRecommend(string? expected, string? model) => store.Edit(root =>
    {
        if (root["subagentRecommendedModel"]?.GetValue<string>() != expected) return false;
        if (string.IsNullOrEmpty(model)) root.Remove("subagentRecommendedModel");
        else if (Models(root).Contains(model)) root["subagentRecommendedModel"] = model;
        else return false;
        return true;
    }) != null;

    public void ChangeModels(IEnumerable<string> additions, string? remove = null)
    {
        var added = additions.ToArray();
        store.Update(root =>
        {
            var ids = Models(root);
            if (remove != null)
            {
                ids.Remove(remove);
                if (root["subagentRecommendedModel"]?.GetValue<string>() == remove) root.Remove("subagentRecommendedModel");
            }
            ids.UnionWith(added);
            root["subagentEnabledModels"] = new JsonArray(ids.Order(StringComparer.Ordinal)
                .Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        });
    }
}
