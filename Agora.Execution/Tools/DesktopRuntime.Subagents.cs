using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed record SubagentSummary(string Id, string Title, string? ModelId, string ParentConversationId,
    string Status, string? ErrorText = null, string? ErrorCode = null);

public sealed partial class DesktopRuntime
{
    public event Action<string>? AgentActivityChanged
    {
        add => Host.AgentSlots!.Changed += value;
        remove => Host.AgentSlots!.Changed -= value;
    }

    public IReadOnlySet<string> ReadGeneratingConversations() => agents.ReadGeneratingConversations();

    public Task DeleteConversationTreeAsync(StoredConversation expected) =>
        DeleteTreeAsync(expected, null);

    private ConversationTreeDeletion TreeDeletion => new(Host, Store, Automation, StopLoop, controls.ForgetDraft);

    internal Task DeleteTreeAsync(StoredConversation expected, BranchDeletion? branch) =>
        TreeDeletion.DeleteTreeAsync(expected, branch);

    AgentLimitSettings IAgentSettings.Limits => new(Settings, Host.AgentSlots!);
    public void SetAgentLimits(int total, int concurrent) => ((IAgentSettings)this).Limits.Set(total, concurrent);

    public bool SubagentsEnabled => agents.Policy.SubagentsEnabled;
    public bool SubagentDeletionEnabled => agents.Policy.SubagentDeletionEnabled;
    public int SubagentTotal => agents.Policy.SubagentTotal;
    public int SubagentConcurrent => agents.Policy.SubagentConcurrent;
    public bool GroupSubagents => agents.Policy.GroupSubagents;
    public string? RecommendedAgentModel => agents.Policy.RecommendedAgentModel;
    public string[] AgentModels() => agents.Policy.AgentModels();

    public static SubagentSummary[] AgentSummaries(string parent, IEnumerable<StoredConversation> conversations,
        IReadOnlySet<string> running) => SubagentResults.AgentSummaries(parent, conversations, running);

    // Android WebUiSubagents.forwardSubagents: a child conversation lists its siblings under the
    // parent it belongs to, and a top-level conversation lists its own children.
    internal static (string? Parent, string Owner) SubagentScope(StoredConversation conversation) =>
        SqliteConversationStore.AgentParent(conversation) is { } parent ? (parent, parent) : (null, conversation.Id);

    private string? EnqueueAgentInput(ConversationRuntime session, OpenAiChatConfiguration selected, JsonObjectPayload input,
        string? child = null, string? result = null)
    {
        var id = session.ConversationId;
        OpenAiChatConfiguration Current() => Guidance.ResolveSelection(selected, model => ReadChatModels(model));
        PreparedGuidance Prepare(JsonObjectPayload value, DraftConsumption? _, IReadOnlySet<string>? denied)
        {
            var config = Current();
            return generation.Prepare(BuildRequest(id, value, config, null), ResolveInstructions(config, id), BuildTools(id, config, false, denied));
        }
        return session.QueueAgentInput(input, Prepare,
            CompactEnabledByDefaultOrSetting ? () => PrepareAutomaticCompactAsync(id, Current()) : null,
            child, result, ChatToolGroups.DisabledGroups(controls.ChatSettings(id)));
    }
}
