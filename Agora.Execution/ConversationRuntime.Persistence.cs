using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class ConversationRuntime
{
    internal Action? BeforeCheckpointWrite { get; set; }

    private async Task<bool> QueueCheckpointAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var write = await InvokeOwnedAsync(() =>
        {
            if (!ReferenceEquals(ownedRun, work) || state is not RunState.Active active ||
                active.Identity != work.CurrentIdentity.RunIdentity() || active.CoroutineSettled)
                return Task.FromResult(false);
            var identity = work.CurrentIdentity;
            var modelId = work.CurrentModelId;
            var previous = work.CheckpointTail;
            var next = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception) { /* Each failed write is reported to its caller; later checkpoints are independent. */ }
                BeforeCheckpointWrite?.Invoke();
                return store.UpdateCheckpoint(identity, modelId, status, patch, Now());
            });
            work.CheckpointTail = next;
            return Track(next);
        }).ConfigureAwait(false);
        return await write.ConfigureAwait(false);
    }

    public async Task<bool> RecoverAsync(RunRecoverySnapshot expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.ConversationId != ConversationId) throw new ArgumentException("Recovery belongs to another conversation.");
        var operation = await InvokeAsync(() =>
        {
            if (ownedRun is not null || acceptedTasks.Any(task => !task.IsCompleted)) return Task.FromResult(false);
            var transition = Apply(new ConversationCommand.Recover(expected));
            var effect = transition.Effects.OfType<RunEffect.RecoverDurableRun>().SingleOrDefault();
            return effect is null ? Task.FromResult(false) : Track(Task.Run(async () =>
            {
                bool success = false;
                Exception? failure = null;
                try { success = store.RecoverOrphan(expected, Now()); }
                catch (Exception error) { failure = error; }
                await InvokeOwnedAsync(() => Apply(new ConversationCommand.RecoveryCompleted(effect.Identity, success))).ConfigureAwait(false);
                if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return success;
            }));
        }, cancellationToken).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }
}
