using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

// One in-flight snapshot published to in-process display observers ahead of the
// durable checkpoint. The message payload is the cumulative patch the worker built.
public sealed record StreamingCheckpointUpdate(string ConversationId, string MessageId,
    StoredMessageStatus Status, JsonObjectPayload Patch)
{
    // Apply to the stored row first. Resolving tool references before merging
    // replaces the resolved segments with the checkpoint's reference-only list.
    public StoredMessage? ApplyTo(StoredMessage previous)
    {
        if (previous.Id != MessageId || previous.ConversationId != ConversationId ||
            previous.Status is not (StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or
                StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling)) return null;
        try
        {
            var payload = CheckpointPayloadMerge.Merge(previous.Payload.Json, Patch);
            return new StoredMessage(previous.Id, previous.ConversationId, previous.ParentId, previous.RunId,
                previous.RunSequence, previous.Role, Status, previous.Timestamp, previous.ModelName,
                previous.ConsumedAtPass, new JsonObjectPayload(payload));
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

public sealed partial class ConversationRuntime
{
    internal Action? BeforeCheckpointWrite { get; set; }

    public event Action<StreamingCheckpointUpdate>? StreamingCheckpointPublished;

    private async Task<bool> PublishStreamingAsync(AcceptedRun work, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var owned = await InvokeOwnedAsync(() =>
            ReferenceEquals(ownedRun, work) && state is RunState.Active active &&
            active.Identity == work.CurrentIdentity.RunIdentity() && !active.CoroutineSettled).ConfigureAwait(false);
        if (!owned) return false;
        // Raised off the mailbox so a slow display handler never delays a run command.
        StreamingCheckpointPublished?.Invoke(new StreamingCheckpointUpdate(ConversationId,
            work.CurrentModelId, status, patch));
        return true;
    }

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
                try { success = store.Recovery.RecoverOrphan(expected, Now()); }
                catch (Exception error) { failure = error; }
                await InvokeOwnedAsync(() => Apply(new ConversationCommand.RecoveryCompleted(effect.Identity, success))).ConfigureAwait(false);
                if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                return success;
            }));
        }, cancellationToken).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }
}
