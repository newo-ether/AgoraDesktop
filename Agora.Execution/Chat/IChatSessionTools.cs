namespace Agora.Execution;

public interface IChatSessionTools
{
    DesktopThinkingOptions ReadChatThinking(string id);
    bool ChatSwitch(string id, string key);
    Task SetChatSwitchAsync(string id, string key, bool enabled);
    Task SetChatLevelAsync(string id, string key, string level);
    ChatToolGroup[] ChatTools(string id, OpenAiChatConfiguration config);
    Task SetChatToolGroupAsync(string id, string group, bool enabled);
    bool WebSearchEnabled { get; }
    bool ShellEnabled { get; }
}
