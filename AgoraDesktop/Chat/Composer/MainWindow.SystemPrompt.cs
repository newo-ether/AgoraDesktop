using System.Threading.Tasks;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task PickSystemPromptAsync()
    {
        string conversation = _conversationId;
        await SystemPromptSelectorAsync(_runtime.ReadConversationSystemPromptId(conversation),
            selected => _runtime.SetConversationSystemPromptAsync(conversation, selected));
        RefreshContextUsage();
    }
}
