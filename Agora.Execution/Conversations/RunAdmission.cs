using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class AcceptedRun
{
    internal required RunEffectIdentity Identity { get; init; }
    internal required RunEffectIdentity CurrentIdentity { get; set; }
    internal required string CurrentModelId { get; set; }
    internal bool Handoff { get; set; }
    internal bool AutomaticCompact { get; set; }
    internal bool IsCompact => CurrentModelId.StartsWith("compact_", StringComparison.Ordinal);
    internal ExecutionContext? Context { get; set; }
    internal required DirectSendRequest Request { get; init; }
    internal Guidance[]? ClaimedGuidance { get; init; }
    internal required StoredRun Run { get; init; }
    internal required StoredMessage[] Messages { get; init; }
    internal required Func<ExecutionContext, Task<ExecutionOutcome>> Worker { get; init; }
    internal required CancellationToken CallerCancellation { get; init; }
    internal CancellationTokenRegistration CallerRegistration { get; set; }
    internal CancellationTokenSource Cancellation { get; } = new();
    internal TaskCompletionSource<bool> Acceptance { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<ExecutionResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ExecutionSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Processing { get; set; } = Task.CompletedTask;
    internal Task CancelWork { get; set; } = Task.CompletedTask;
    internal Task<ExecutionOutcome>? WorkerTask { get; set; }
    internal Task CheckpointTail { get; set; } = Task.CompletedTask;
    internal Task<ExecutionResult>? TerminalWrite { get; set; }
}

internal sealed class RunAdmission(SqliteConversationStore store)
{
    // Deterministic fault injection at the actual commit boundary, unavailable to application callers.
    internal Action? BeforeAdmissionCommit { get; set; }
    internal Action? AfterAdmissionCommit { get; set; }

    internal static AcceptedRun Prepare(RunEffectIdentity identity, string modelId, DirectSendRequest request,
        Func<ExecutionContext, Task<ExecutionOutcome>> worker, CancellationToken cancellationToken, Guidance[]? batch)
    {
        var at = Now();
        return new AcceptedRun
        {
            Identity = identity, CurrentIdentity = identity, CurrentModelId = modelId,
            Request = request, Worker = worker, CallerCancellation = cancellationToken, ClaimedGuidance = batch,
            Run = new StoredRun(identity.RunId, identity.ConversationId, request.ParentRunId, RunStatus.Active, 0, at, at),
            Messages = Guidance.AdmissionRows(request, batch, identity.RunId, at, modelId)
        };
    }

    internal (StoredRun? Durable, Exception? Error) Commit(AcceptedRun work)
    {
        Exception? admissionError = null;
        try
        {
            BeforeAdmissionCommit?.Invoke();
            if (work.Request.ReplaceOutput is { } target)
                store.ReplaceOutputGraph(work.Identity, work.Run, work.Messages.Single(), target,
                    work.Request.ExpectedSelections!, Now(), work.Request.TouchConversation);
            else
                store.CommitAdmission(work.Identity, work.Run, work.Messages,
                    work.Messages.Select(message => new BranchSelection(message.ParentId, message.Id)).ToArray(),
                    work.Request.ConversationModelId, Now(), work.Request.TouchConversation,
                    work.Request.NewConversation, work.Request.ExpectedSelections, work.Request.DraftConsumption);
            AfterAdmissionCommit?.Invoke();
        }
        catch (Exception error) { admissionError = error; }
        // Never abandon an uncertain transaction without re-reading the exact proposed Run.
        var durable = store.FindRun(work.Identity.ConversationId, work.Identity.RunId);
        return (durable, admissionError);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
