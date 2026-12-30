using Agora.Storage;

namespace Agora.Execution;

internal sealed class ChatToolPolicy(DesktopSettingsStore settings, SqliteConversationStore store,
    ChatControls controls, Func<string, bool, bool> readSwitch)
{
    internal bool ReadSwitch(string key, bool fallback) => readSwitch(key, fallback);
    internal bool IsAgent(string id) => store.IsAgent(id);
    internal bool LocalShellEnabled => readSwitch("localShellEnabled", false);
    internal bool AutomationToolsEnabled => readSwitch("automationToolsEnabled", false);
    internal bool ReplayReasoning => readSwitch("replayReasoningInHistory", false);
    internal int WebSearchLimit => GenerationPreferences.SettingInt(settings.Read().Element, "webSearchNumResults", 5, 1, 10);

    public bool AccessPastConversations => ReadSwitch("accessPastConversations", true);
    public int SearchMatchLimit => GenerationPreferences.SettingInt(settings.Read().Element, "searchMatchLimit", 10, 5, 30);
    public int SearchContextWindow => GenerationPreferences.SettingInt(settings.Read().Element, "searchContextWindow", 8, 4, 32);

    internal bool CanReadHistory(string caller) => AccessPastConversations && !store.IsAgent(caller) &&
        !ChatToolGroups.DisabledGroups(controls.ChatSettings(caller)).Contains(ChatToolGroups.HistoryGroup);

    public static IReadOnlyList<int> QuestionTimeouts { get; } = Array.AsReadOnly(new[] { 1, 2, 5, 10, 15, 30, 60 });

    public int QuestionTimeoutMinutes
    {
        get
        {
            int value = GenerationPreferences.SettingInt(settings.Read().Element, "askUserTimeoutMinutes", 5, 1, 60);
            return QuestionTimeouts.Contains(value) ? value : 5;
        }
    }

    public bool PlanAfterCompact => ReadSwitch("planAfterCompact", true);
    public bool TodoEnabled => ReadSwitch("todoEnabled", true);
    public bool GoalEnabled => ReadSwitch("goalEnabled", true);

    internal bool CanLinkAttachments(string conversationId) =>
        controls.ShellEnabled && LocalShellEnabled && controls.ChatSwitch(conversationId, "shellEnabled");
}
