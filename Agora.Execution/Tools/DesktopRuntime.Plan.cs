using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed record PlanTodo(string Content, string Status = "pending");
public sealed record PlanGoal(string Objective, string Status);
public sealed record ConversationPlan(PlanTodo[] Todos, PlanGoal? Goal);

public sealed partial class DesktopRuntime
{
    private OpenAiChatConfiguration ConfigurePlan(OpenAiChatConfiguration config, string? id)
    {
        if (id != null && PlanAfterCompact && !DisabledGroups(ChatSettings(id)).Contains("todo"))
            config.Plan = new(TodoEnabled, GoalEnabled);
        return config;
    }

    public bool PlanAfterCompact => ReadSwitch("planAfterCompact", true);
    public bool TodoEnabled => ReadSwitch("todoEnabled", true);
    public bool GoalEnabled => ReadSwitch("goalEnabled", true);

    public static ConversationPlan ReadPlan(StoredConversation? chat) => ConversationPlanTools.ReadPlan(chat);

    private IEnumerable<AgentTool> PlanTools(string id) =>
        new ConversationPlanTools(Host, Store, () => TodoEnabled, () => GoalEnabled,
            chat => !DisabledGroups(ChatSettings(chat)).Contains("todo")).Definitions(id);
}

public sealed partial class ConversationRuntime
{
    // Check the reducer-owned identity inside the mailbox immediately before the mutation.
    internal bool OwnsToolBatch(RunEffectIdentity owner) =>
        state is RunState.Active { ToolPhase: RunToolPhase.Executing current } && current.BatchIdentity == owner;
}
