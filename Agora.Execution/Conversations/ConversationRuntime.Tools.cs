using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    private ExecutionContext CreateContext(AcceptedRun work) => new(work.CurrentIdentity, work.CurrentModelId,
        work.Cancellation.Token, (status, patch) => QueueCheckpointAsync(work, status, patch),
        (status, patch) => PublishStreamingAsync(work, status, patch),
        command => InvokeOwnedAsync(() => Apply(command)),
        (commit, toolMessageId, roundPayload, aggregatePatch, results) =>
            ContinueToolsAsync(work, commit, toolMessageId, roundPayload, aggregatePatch, results));

    private async Task<bool> ContinueToolsAsync(AcceptedRun work, RunEffectIdentity commit, string toolMessageId,
        JsonObjectPayload roundPayload, JsonObjectPayload aggregatePatch, IReadOnlyList<StoredMessage> results)
    {
        var operation = await InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(ownedRun, work) || state is not RunState.Active active ||
                active.ToolPhase is not RunToolPhase.Committing phase || phase.CommitIdentity != commit)
                return Task.FromResult(false);
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                return await InvokeOwnedAsync(() =>
                {
                    if (state is not RunState.Active current || current.ToolPhase is not RunToolPhase.Committing pending ||
                        pending.CommitIdentity != commit) return false;
                    StoredMessage model;
                    try
                    {
                        // Stop cannot interleave between durable pass advance and its exact reducer bind.
                        model = store.ContinueToolGeneration(commit, work.CurrentModelId, toolMessageId,
                            roundPayload, aggregatePatch, results, Now());
                    }
                    catch
                    {
                        Apply(new ConversationCommand.ToolRoundCommitted(commit, false));
                        throw;
                    }
                    RetireAgentGuidance();
                    var completed = Apply(new ConversationCommand.ToolRoundCommitted(commit, true));
                    if (!completed.Effects.OfType<RunEffect.ContinueProviderPass>().Any())
                        throw new InvalidOperationException("Committed tools lost continuation authority.");
                    var identity = new RunEffectIdentity(commit.ConversationId, commit.OwnerToken, commit.RunId,
                        checked(commit.Pass + 1), "pass-" + checked(commit.Pass + 1));
                    var bound = Apply(new ConversationCommand.BindRun(identity.RunIdentity()));
                    if (bound.Rejection is not null) throw new InvalidOperationException("Committed pass could not bind.");
                    work.CurrentIdentity = identity;
                    work.CurrentModelId = model.Id;
                    work.Context!.Advance(identity, model.Id);
                    return true;
                }).ConfigureAwait(false);
            });
            work.CheckpointTail = next;
            return Track(next);
        }).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }
}
