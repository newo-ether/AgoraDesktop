using Agora.Storage;

namespace Agora.Execution;

// The generation outlives its presentation. Observe completion even when a
// navigation has stopped waiting on acceptance or removed the original view.
public sealed class BranchReplacement
{
    private readonly StoredMessage source;
    private readonly Task<bool> acceptance;
    public string RunId { get; }
    public Task<ExecutionSettlement> Completion { get; }

    public sealed record Target(string? EditedUser);

    internal BranchReplacement(StoredMessage source, ExecutionRun run)
    {
        this.source = source;
        RunId = run.Identity.RunId;
        acceptance = run.Acceptance;
        Completion = run.ObserveCompletionAsync();
        if (source.ConversationId != run.Identity.ConversationId)
            throw new InvalidOperationException("Branch generation belongs to another conversation.");
    }

    public async Task WaitForAdmissionAsync(CancellationToken display)
    {
        if (await acceptance.WaitAsync(display).ConfigureAwait(false)) return;
        var settlement = await Completion.WaitAsync(display).ConfigureAwait(false);
        if (settlement.Failure is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        throw new InvalidOperationException("Branch input did not commit.");
    }

    // A committed Run may already be terminal, or a concurrent action may
    // already have chosen a different sibling. Only the selected path owns UI.
    public Target? Resolve(DurableGraphSnapshot? graph)
    {
        if (!acceptance.IsCompletedSuccessfully || !acceptance.Result || graph == null ||
            graph.Conversation.Id != source.ConversationId || !graph.Messages.Contains(source) ||
            !graph.Runs.Any(run => run.Id == RunId)) return null;
        var path = DesktopRuntime.SelectedMessages(graph);
        if (path.Any(row => row.Id == source.Id)) return null;
        var first = path.FirstOrDefault(row => row.RunId == RunId);
        if (first is null) return null;
        if (source.Role == StoredMessageRole.Model) return new Target(EditedUser: null);
        return first.Role == StoredMessageRole.User && first.ParentId == source.ParentId ? new(first.Id) : null;
    }
}
