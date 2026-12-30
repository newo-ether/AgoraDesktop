using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed record PlanTodo(string Content, string Status = "pending");
public sealed record PlanGoal(string Objective, string Status);
public sealed record ConversationPlan(PlanTodo[] Todos, PlanGoal? Goal);
