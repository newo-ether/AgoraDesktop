namespace Agora.Execution;

// Notification presentation needs identity and priority only. Keep command
// text, questions and the authority to answer them inside their controllers.
public interface IChatAlertSource
{
    bool NotifyReplies { get; }
    bool NotifyTasks { get; }
    bool IsVoiceCall(string conversationId);
    bool ShouldNotifyCompletion(string id, bool task, bool completed, bool inCallAtCompletion);
    IEnumerable<(string ChatId, bool FromAutomation, string RequestId, bool Approval)> PendingAlerts { get; }
}
