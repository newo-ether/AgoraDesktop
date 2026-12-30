using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal delegate ExecutionRun? StartGuidanceBatch(PreparedGuidance prepared, Guidance[]? batch);

// Mutations run inside the conversation mailbox. Preparation alone runs outside it.
internal sealed class GuidanceQueue(SqliteConversationStore store, RunOwnership turn, ConversationMailbox mailbox,
    StartGuidanceBatch startBatch, Action releaseAgentWhenIdle)
{
    private Guidance? preparingItem;
    private bool PreparingGuidance => preparingItem != null;
    private bool skipGuidancePreparation;
    private readonly List<Guidance> guidance = [];
    private bool blockAutomaticGuidance;
    private PreparedGuidance? afterRun;
    private Guidance? afterCompact;

    private string ConversationId => turn.ConversationId;
    internal bool HasItems => guidance.Count != 0;
    internal bool HasPending => HasItems || PreparingGuidance;
    internal bool RequiresGraph => HasPending || afterRun is not null || afterCompact is not null;
    internal bool ContainsRemote(string clientId) => guidance.Any(item => item.RemoteClientId == clientId);
    internal void AllowAutomatic() => blockAutomaticGuidance = false;

    internal void CancelFollowUp(bool block = false)
    {
        afterRun = null;
        afterCompact = null;
        if (block) blockAutomaticGuidance = true;
    }

    internal void ClearForDeletion(Action release)
    {
        guidance.Clear();
        PendingGuidanceError = null;
        release();
        NotifyQueue();
    }

    internal void AdmissionFailed(AcceptedRun work)
    {
        if (work.ClaimedGuidance is not null)
        {
            Guidance.Restore(guidance, work.ClaimedGuidance);
            NotifyQueue();
        }
        releaseAgentWhenIdle();
        if (work.AutomaticCompact)
        {
            blockAutomaticGuidance = true;
            afterCompact = null;
            skipGuidancePreparation = false;
        }
    }

    // The UI sees only unclaimed manual input. Never expose a worker, path or hidden continuation.
    internal event Action? QueueChanged;

    private void SyncQueuedMedia(DraftConsumption? draft = null) =>
        store.SetQueuedMedia(ConversationId, guidance.Concat(turn.Current?.ClaimedGuidance ?? []).Select(entry => entry.Input), draft);

    private void NotifyQueue(DraftConsumption? draft = null)
    {
        SyncQueuedMedia(draft);
        // Subscribers own only their projections. A detached view cannot
        // interrupt another view or roll back an admitted queue entry.
        foreach (var observer in Delegate.EnumerateInvocationList(QueueChanged))
        {
            try { observer(); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Queue observer failed ({0})", error.GetType().Name);
            }
        }
    }

    internal Task<QueuedMessage[]> ReadQueueAsync() => mailbox.InvokeAsync(() =>
        guidance.Where(item => item.Visible).Select(item => item.Preview()).ToArray());

    internal Task<QueuedMessage[]> ReadManualQueueAsync() => mailbox.InvokeAsync(() =>
        Guidance.CaptureManual(guidance, ProtectedItem, turn.Current is { } work && !work.Acceptance.Task.IsCompletedSuccessfully
            ? work.ClaimedGuidance : null));

    // A queued item stays visible as it enters preparation. Protect the exact
    // owner, not its successor if the local UI discards it before completion.
    private Guidance? ProtectedItem => preparingItem ?? (PendingGuidanceError == null ? null : guidance.LastOrDefault());

    internal Task<bool> RemoveQueuedAsync(string id) => mailbox.InvokeAsync(() => RemoveQueued(id, manualOnly: false));

    internal Task<bool> RemoveManualQueuedAsync(string id, CancellationToken token) =>
        mailbox.InvokeAsync(() => RemoveQueued(id, manualOnly: true), token);

    private bool RemoveQueued(string id, bool manualOnly)
    {
        int index = guidance.FindIndex(item => item.Id == id && (manualOnly ? item.CanRecall(ProtectedItem) : item.Visible));
        if (index < 0) return false;
        if (guidance[index] is { ChildId: { } child, ResultId: { } receipt })
            store.DismissAgentResult(ConversationId, child, receipt);
        var voice = guidance[index].Voice;
        guidance.RemoveAt(index);
        releaseAgentWhenIdle();
        if (index == guidance.Count) { skipGuidancePreparation = false; PendingGuidanceError = null; }
        NotifyQueue();
        voice?.Claim.TrySetResult(null);
        if (voice?.FramePath is { } path) store.ReleaseVoiceFrame(path);
        return true;
    }

    internal Exception? PendingGuidanceError { get; private set; }

    internal Task RetryGuidanceAsync() => mailbox.InvokeAsync(() => { blockAutomaticGuidance = false; PendingGuidanceError = null; DrainGuidance(); return true; });

    internal Task<int> PendingGuidanceCountAsync() => mailbox.InvokeAsync(() => guidance.Count);

    internal SendReceipt Enqueue(JsonObjectPayload input, BuildGuidance build, Func<Task<PreparedGuidance?>>? prepare,
        VoiceAdmission? voice, DraftConsumption? draft, Func<IReadOnlySet<string>>? deniedGroups)
    {
        blockAutomaticGuidance = false;
        bool preparing = turn.State is RunState.Idle && guidance.Count == 0 && prepare is not null;
        if (!preparing)
        {
            var identity = new RunEffectIdentity(ConversationId, turn.NextOwnerToken(), Guid.NewGuid().ToString("N"), 0,
                "guidance-" + Guid.NewGuid().ToString("N"));
            var decision = turn.Apply(new ConversationCommand.SendRequested(identity, hasPendingGuidance: guidance.Count != 0));
            if (decision.Rejection is not null || !decision.Effects.Any(e => e is RunEffect.AcceptGuidance or
                RunEffect.AwaitRunRelease or RunEffect.DrainGuidanceFirst)) return new SendReceipt(null, false);
        }
        // Queue acceptance transfers the draft once. Building the eventual
        // batch must never consume whatever the editor now owns.
        var queued = new Guidance(input, build, prepare)
            { DeniedGroups = deniedGroups?.Invoke(), ManualInput = !input.Element.TryGetProperty("source", out _), Preparing = preparing, Voice = voice };
        guidance.Add(queued);
        try
        {
            if (preparing) SyncQueuedMedia(draft);
            else NotifyQueue(draft);
        }
        catch
        {
            guidance.Remove(queued);
            throw;
        }
        if (turn.State is RunState.Idle) DrainGuidance();
        return new SendReceipt(null, true) { QueueId = queued.Id, QueuedVoiceRun = voice?.Claim.Task };
    }

    internal void ValidateGuidanceRequest(DirectSendRequest request)
    {
        if (request.ConversationId != ConversationId) throw new ArgumentException("Guidance belongs to another conversation.");
    }

    internal Task BlockAutomaticGuidanceAsync(ExecutionContext context) => mailbox.InvokeOwnedAsync(() =>
    { if (turn.Current?.Context == context) blockAutomaticGuidance = true; return true; });

    internal async Task HandoffToolBoundaryAsync(ExecutionContext context, PreparedGuidance? compact,
        Func<JsonObjectPayload, DirectSendRequest> build, Func<ExecutionContext, Task<ExecutionOutcome>> worker)
    {
        bool accepted = await mailbox.InvokeOwnedAsync(() =>
        {
            if (turn.Current?.Context != context || turn.State is not RunState.Active active || active.ProviderPhase is not null ||
                active.ToolPhase is not RunToolPhase.None) return false;
            if (compact is null && guidance.All(item => item.ChildId != null)) return false;
            if (compact is not null) afterRun = compact;
            else blockAutomaticGuidance = false;
            afterCompact = new Guidance(new JsonObjectPayload("{\"text\":\"Continue.\"}"), (value, _, _) => new(build(value), worker), SkipPreparation: true);
            turn.Current.Handoff = true;
            return true;
        }).ConfigureAwait(false);
        if (accepted) throw new ToolBoundaryHandoff();
    }

    internal void ContinueAfterRun(AcceptedRun work, ExecutionResult result)
    {
        if (mailbox.Closing) { afterRun = null; afterCompact = null; return; }
        if (work.Handoff && (!result.Persisted || result.Status != RunStatus.Completed))
        { afterRun = null; afterCompact = null; }
        if (work.Handoff && result.Persisted && result.Error is null && result.Status == RunStatus.Completed && afterRun is { } prepared)
        {
            afterRun = null;
            var run = startBatch(prepared, null);
            if (run is null) { blockAutomaticGuidance = true; return; }
            turn.Current!.AutomaticCompact = true;
            return;
        }
        if (work.AutomaticCompact)
        {
            var row = store.ReadChatMessage(ConversationId, work.CurrentModelId)?.Message;
            if (!result.Persisted || result.Error is not null || result.Status != RunStatus.Completed || row?.Status != StoredMessageStatus.Success)
            { blockAutomaticGuidance = true; afterCompact = null; return; }
            skipGuidancePreparation = true;
        }
        if ((work.Handoff && result.Status == RunStatus.Completed) || work.AutomaticCompact)
        {
            var continuation = afterCompact;
            afterCompact = null;
            if (guidance.Count == 0 && continuation is not null) guidance.Add(continuation);
        }
        if (result.Persisted && (!work.IsCompact || result.Status == RunStatus.Completed)) DrainGuidance();
    }

    internal bool CanAdmitAutomation => !blockAutomaticGuidance && afterCompact is null &&
        turn.State is RunState.Idle && turn.Current is null && !HasPending && !mailbox.Closing;

    internal string? QueueAgentInput(JsonObjectPayload input, BuildGuidance build,
        Func<Task<PreparedGuidance?>>? prepare, string? child = null, string? result = null, IReadOnlySet<string>? deniedGroups = null)
    {
        if (child != null)
        {
            if (guidance.Concat(turn.Current?.ClaimedGuidance ?? []).Any(g => g.ChildId == child && g.ResultId == result)) return null;
            guidance.RemoveAll(g => g.ChildId == child);
        }
        var entry = new Guidance(input, build, prepare) { ChildId = child, ResultId = result, DeniedGroups = deniedGroups };
        guidance.Add(entry);
        NotifyQueue();
        return entry.Id;
    }

    internal void RetireAgentGuidance()
    {
        if (guidance.RemoveAll(g => g.ChildId != null && !store.HasPendingAgentResult(ConversationId, g.ChildId, g.ResultId!)) != 0)
            NotifyQueue();
    }

    internal void DrainGuidance()
    {
        if (mailbox.Maintenance || blockAutomaticGuidance || mailbox.Closing ||
            turn.State is not RunState.Idle || turn.Current is not null || !HasItems || PreparingGuidance) return;
        RetireAgentGuidance();
        if (guidance.Count == 0) return;
        var selected = guidance[^1];
        if (!skipGuidancePreparation && !selected.SkipPreparation && selected.Prepare is { } prepare)
        {
            preparingItem = selected;
            mailbox.Track(Task.Run(async () =>
            {
                PreparedGuidance? prepared = null;
                Exception? failure = null;
                try { prepared = await prepare().ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
                await mailbox.InvokeOwnedAsync(() =>
                {
                    preparingItem = null;
                    selected.Preparing = false;
                    RetireAgentGuidance();
                    if (!ReferenceEquals(selected, guidance.LastOrDefault()))
                    {
                        DrainGuidance();
                        return false;
                    }
                    if (failure is not null) { PendingGuidanceError = failure; NotifyQueue(); return false; }
                    if (mailbox.Maintenance || mailbox.Closing) { NotifyQueue(); return false; }
                    PendingGuidanceError = null;
                    if (prepared is not null)
                    {
                        var compact = startBatch(prepared, null);
                        if (compact is null) { NotifyQueue(); return false; }
                        skipGuidancePreparation = true;
                        NotifyQueue();
                    }
                    else
                    {
                        skipGuidancePreparation = true;
                        DrainGuidance();
                        if (guidance.Contains(selected)) NotifyQueue();
                    }
                    return true;
                }).ConfigureAwait(false);
                return true;
            }));
            return;
        }
        skipGuidancePreparation = false;
        // The mailbox owns this exact batch until durable acceptance; newer input cannot overtake it.
        var batch = guidance.ToArray();
        try
        {
            var prepared = Guidance.PrepareBatch(batch);
            ValidateGuidanceRequest(prepared.Request);
            var run = startBatch(prepared, batch);
            if (run is null) return;
            guidance.RemoveRange(0, batch.Length);
            foreach (var item in batch) item.Voice?.Claim.TrySetResult(run);
            PendingGuidanceError = null;
            NotifyQueue();
        }
        catch (Exception error)
        {
            PendingGuidanceError = error;
            NotifyQueue();
            // No accepted Run means the original batch remains at the front for an explicit retry.
        }
    }
}
